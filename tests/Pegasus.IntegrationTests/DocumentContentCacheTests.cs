using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azure;
using Azure.Core;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using System.Data.Common;
using System.Data.SqlTypes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Operations;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure;
using Pegasus.Infrastructure.Custody;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Infrastructure.Reports;
using SkiaSharp;
using System.Diagnostics;
using Xunit.Abstractions;

namespace Pegasus.IntegrationTests;

public sealed class DocumentContentCacheTests(ITestOutputHelper output)
{
    [Fact]
    [Trait("Category", "Corpus")]
    public async Task GenuineImageColdWarmExpiryAndExactVersionRehydrationAreMeasured()
    {
        var sample = GenuineMultiFormatCorpus.ReadSelected(".jpg", expectedHash: null);
        var estate = await Estate.CreateAsync(sample.Bytes);
        await using (estate)
        {
            const int iterations = 5;
            var cold = new Measurement[iterations];
            var warm = new Measurement[iterations];
            for (var index = 0; index < iterations; index++)
            {
                var downloadsBeforeCold = estate.Box.Downloads;
                cold[index] = await MeasureReadAsync(estate.Reader, estate.Request, sample.Bytes);
                Assert.Equal(downloadsBeforeCold + 1, estate.Box.Downloads);
                Assert.Equal("box-version-1", estate.Box.RequestedVersion);

                var downloadsBeforeWarm = estate.Box.Downloads;
                warm[index] = await MeasureReadAsync(estate.Reader, estate.Request, sample.Bytes);
                Assert.Equal(downloadsBeforeWarm, estate.Box.Downloads);

                await using var db = await estate.Database.CreateContextAsync();
                var entry = await db.Set<DocumentContentCacheEntryEntity>().SingleAsync();
                entry.ExpiresAtUtc = estate.Clock.GetUtcNow().AddTicks(-1);
                await db.SaveChangesAsync();
                var cleanup = await estate.Reader.ExecuteAsync(1, default);
                Assert.Equal(1, cleanup.Deleted);
            }

            var downloadsBeforeRehydrate = estate.Box.Downloads;
            await using var rehydrated = await estate.Reader.OpenAsync(estate.Request, default);
            Assert.Equal(sample.Bytes, await ReadAsync(rehydrated.Content));
            Assert.Equal(downloadsBeforeRehydrate + 1, estate.Box.Downloads);
            Assert.Equal("box-version-1", estate.Box.RequestedVersion);

            WriteMeasurements("cold", cold, sample.Bytes.LongLength);
            WriteMeasurements("warm", warm, sample.Bytes.LongLength);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ColdExactVersionBecomesWarmAndSuccessfulAccessExtendsIdleExpiry(bool systemWorker)
    {
        var bytes = "cached exact version"u8.ToArray();
        var estate = await Estate.CreateAsync(bytes);
        await using (estate)
        {
            var request = systemWorker
                ? estate.Request with { Actor = ActionActor.SystemWorker("intake-processing") }
                : estate.Request;
            await using var cold = await estate.Reader.OpenAsync(request, CancellationToken.None);
            Assert.Equal(bytes, await ReadAsync(cold.Content));
            Assert.Equal(1, estate.Box.Downloads);
            Assert.Equal("box-version-1", estate.Box.RequestedVersion);
            // The winning publish records the upload response's ETag without a HEAD.
            Assert.Equal(0, estate.Blob.PropertiesReads);
            await using (var published = await estate.Database.CreateContextAsync())
            {
                Assert.Equal(
                    "\"1\"",
                    (await published.Set<DocumentContentCacheEntryEntity>().SingleAsync()).ETag);
            }

            estate.Clock.Advance(TimeSpan.FromHours(5));
            estate.Box.Unavailable = true;
            await using var warm = await estate.Reader.OpenAsync(request, CancellationToken.None);
            Assert.Equal(bytes, await ReadAsync(warm.Content));
            Assert.Equal(1, estate.Box.Downloads);
            await using var db = await estate.Database.CreateContextAsync();
            Assert.Equal(
                estate.Clock.GetUtcNow().AddDays(14),
                (await db.Set<DocumentContentCacheEntryEntity>().SingleAsync()).ExpiresAtUtc);
        }
    }

    /// <summary>
    /// A video preview's seek reads only its range from the warm cache copy,
    /// pinned to the ETag recorded when that copy was verified at publication.
    /// Any other read is whole and
    /// verified.
    /// </summary>
    [Fact]
    public async Task AWarmSeekableReadFetchesOnlyTheRangeItIsSoughtToPinnedToThePublishedETag()
    {
        var bytes = Enumerable.Range(0, 64).Select(value => (byte)value).ToArray();
        var estate = await Estate.CreateAsync(bytes);
        await using (estate)
        {
            var seekable = estate.Request with { Seekable = true };
            await using (var cold = await estate.Reader.OpenAsync(seekable, CancellationToken.None))
            {
                Assert.Equal(bytes, await ReadAsync(cold.Content));
            }
            Assert.Equal(1, estate.Box.Downloads);

            var downloadsBefore = estate.Blob.Downloads.Length;
            await using (var whole = await estate.Reader.OpenAsync(estate.Request, CancellationToken.None))
            {
                Assert.IsNotType<CachedObjectRangeStream>(whole.Content);
                Assert.Equal(bytes, await ReadAsync(whole.Content));
            }
            Assert.Equal((0L, (long?)null), (estate.Blob.Downloads[downloadsBefore].Offset, estate.Blob.Downloads[downloadsBefore].Length));

            downloadsBefore = estate.Blob.Downloads.Length;
            await using var warm = await estate.Reader.OpenAsync(seekable, CancellationToken.None);
            Assert.True(warm.Content.CanSeek);
            Assert.Equal(bytes.LongLength, warm.Content.Length);
            Assert.Equal(downloadsBefore, estate.Blob.Downloads.Length);

            warm.Content.Seek(40, SeekOrigin.Begin);
            var slice = new byte[8];
            await warm.Content.ReadExactlyAsync(slice);
            Assert.Equal(bytes[40..48], slice);
            var ranged = Assert.Single(estate.Blob.Downloads.Skip(downloadsBefore));
            Assert.Equal(40L, ranged.Offset);
            Assert.Equal(new ETag("\"1\""), ranged.IfMatch);
            Assert.Equal(1, estate.Box.Downloads);
        }
    }

    [Fact]
    public async Task ASeekableReadOfAChangedOrUnpinnedCacheCopyIsReadWholeAndVerified()
    {
        var bytes = "a video's cached bytes"u8.ToArray();
        var estate = await Estate.CreateAsync(bytes);
        await using (estate)
        {
            var seekable = estate.Request with { Seekable = true };
            await using (var cold = await estate.Reader.OpenAsync(seekable, CancellationToken.None))
            {
                _ = await ReadAsync(cold.Content);
            }

            // The object's ETag is no longer the one verified at publication.
            estate.Blob.ReplaceContent(bytes);
            await using (var changed = await estate.Reader.OpenAsync(seekable, CancellationToken.None))
            {
                Assert.IsNotType<CachedObjectRangeStream>(changed.Content);
                Assert.Equal(bytes, await ReadAsync(changed.Content));
            }

            // An entry with no recorded ETag cannot be pinned.
            await using (var db = await estate.Database.CreateContextAsync())
            {
                (await db.Set<DocumentContentCacheEntryEntity>().SingleAsync()).ETag = null;
                await db.SaveChangesAsync();
            }
            await using (var unpinned = await estate.Reader.OpenAsync(seekable, CancellationToken.None))
            {
                Assert.IsNotType<CachedObjectRangeStream>(unpinned.Content);
                Assert.Equal(bytes, await ReadAsync(unpinned.Content));
            }
            Assert.All(estate.Blob.Downloads, download => Assert.Equal(0L, download.Offset));
        }
    }

    [Fact]
    public async Task ConfirmedIntakeAssetWithRemoteIdsOpensThroughTheProductionLogicalReader()
    {
        var bytes = "confirmed intake custody"u8.ToArray();
        var estate = await Estate.CreateAsync(bytes);
        await using (estate)
        {
            await using var content = await estate.Reader.OpenAsync(estate.Request, CancellationToken.None);

            Assert.Equal(bytes, await ReadAsync(content.Content));
            Assert.Equal(1, estate.Box.Downloads);
        }
    }

    [Fact]
    public async Task IntakeAssetFiledOnItsCaseOpensFromTheCaseFolderWithoutACaseRequest()
    {
        var bytes = "case-filed intake custody"u8.ToArray();
        var estate = await Estate.CreateAsync(bytes);
        await using (estate)
        {
            // Case custody filed the asset: its confirmed copy is in the Case
            // folder, and no holding copy exists.
            estate.Box.FileParent = "case-root";
            await using (var db = await estate.Database.CreateContextAsync())
            {
                (await db.Set<IntakeAssetEntity>().SingleAsync()).BoxParentFolderId = "case-root";
                await db.SaveChangesAsync();
            }

            await using var content = await estate.Reader.OpenAsync(estate.Request, CancellationToken.None);

            Assert.Equal(bytes, await ReadAsync(content.Content));
        }
    }

    [Fact]
    public async Task IntakeAssetOutsideItsRecordedFolderCannotOpen()
    {
        var estate = await Estate.CreateAsync("misplaced intake custody"u8.ToArray());
        await using (estate)
        {
            await using (var db = await estate.Database.CreateContextAsync())
            {
                (await db.Set<IntakeAssetEntity>().SingleAsync()).BoxParentFolderId = "case-root";
                await db.SaveChangesAsync();
            }

            await Assert.ThrowsAsync<InvalidDataException>(
                () => estate.Reader.OpenAsync(estate.Request, CancellationToken.None));

            // The content is asked for while the file's folder is being checked,
            // so at most that one request was made. Its bytes were refused with
            // the file: the read threw and handed nothing over.
            Assert.InRange(estate.Box.Downloads, 0, 1);
        }
    }

    [Fact]
    public async Task IntakeAssetWithoutARecordedFolderCannotOpen()
    {
        var estate = await Estate.CreateAsync("unplaced intake custody"u8.ToArray());
        await using (estate)
        {
            await using (var db = await estate.Database.CreateContextAsync())
            {
                (await db.Set<IntakeAssetEntity>().SingleAsync()).BoxParentFolderId = null;
                await db.SaveChangesAsync();
            }

            await Assert.ThrowsAsync<IntakeCustodyUnavailableException>(
                () => estate.Reader.OpenAsync(estate.Request, CancellationToken.None));

            Assert.Equal(0, estate.Box.Downloads);
        }
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("failed")]
    public async Task IntakeAssetWithStaleRemoteIdsButUnconfirmedCustodyCannotOpen(string custodyStatus)
    {
        var estate = await Estate.CreateAsync("stale intake custody"u8.ToArray());
        await using (estate)
        {
            await using (var db = await estate.Database.CreateContextAsync())
            {
                (await db.Set<IntakeAssetEntity>().SingleAsync()).CustodyStatus = custodyStatus;
                await db.SaveChangesAsync();
            }

            await Assert.ThrowsAsync<IntakeCustodyUnavailableException>(
                () => estate.Reader.OpenAsync(estate.Request, CancellationToken.None));

            Assert.Equal(0, estate.Box.Downloads);
        }
    }

    /// <summary>
    /// A system read of a received file whose Box custody is not confirmed
    /// (OCR, and the instruction reading after it) gets the copy intake
    /// retained: Box is asked for nothing and no cache entry is written.
    /// </summary>
    [Theory]
    [InlineData("pending", true)]
    [InlineData("unknown", true)]
    [InlineData("failed", true)]
    [InlineData("confirmed", false)]
    public async Task IntakeAssetBeforeCustodyIsServedFromTheRetainedCopy(string custodyStatus, bool folderRecorded)
    {
        var bytes = "scan retained before custody"u8.ToArray();
        var estate = await Estate.CreateAsync(bytes);
        await using (estate)
        {
            await using (var db = await estate.Database.CreateContextAsync())
            {
                var asset = await db.Set<IntakeAssetEntity>().SingleAsync();
                asset.CustodyStatus = custodyStatus;
                asset.BoxParentFolderId = folderRecorded ? asset.BoxParentFolderId : null;
                await db.SaveChangesAsync();
            }
            var reader = await estate.RetainedCopyPublisherAsync(
                new RetainedCopies(new() { ["staging"] = bytes }));

            await using var read = await reader.OpenAsync(
                estate.Request with { BeforeCustody = true }, CancellationToken.None);

            Assert.Equal(bytes, await ReadAsync(read.Content));
            Assert.Equal(estate.Request.IntakeAssetId, read.IntakeAssetId);
            Assert.Equal(0, estate.Box.Downloads);
            Assert.Equal(0, estate.Blob.UploadCount);
            await using var check = await estate.Database.CreateContextAsync();
            Assert.False(await check.Set<DocumentContentCacheEntryEntity>().AnyAsync());
        }
    }

    /// <summary>
    /// Without a retained copy the read is refused as unavailable custody, the
    /// refusal a read without the flag gets, so OCR retries as before.
    /// </summary>
    [Fact]
    public async Task IntakeAssetBeforeCustodyWithoutARetainedCopyIsStillUnavailable()
    {
        var estate = await Estate.CreateAsync("scan not yet retained"u8.ToArray());
        await using (estate)
        {
            await using (var db = await estate.Database.CreateContextAsync())
            {
                (await db.Set<IntakeAssetEntity>().SingleAsync()).CustodyStatus = "pending";
                await db.SaveChangesAsync();
            }
            var reader = await estate.RetainedCopyPublisherAsync(new RetainedCopies(new()));

            await Assert.ThrowsAsync<IntakeCustodyUnavailableException>(() => reader.OpenAsync(
                estate.Request with { BeforeCustody = true }, CancellationToken.None));
            Assert.Equal(0, estate.Box.Downloads);
        }
    }

    /// <summary>A retained copy that no longer holds the recorded bytes is refused, not handed over.</summary>
    [Fact]
    public async Task IntakeAssetBeforeCustodyWhoseRetainedCopyDiffersIsRefused()
    {
        var estate = await Estate.CreateAsync("scan as received"u8.ToArray());
        await using (estate)
        {
            await using (var db = await estate.Database.CreateContextAsync())
            {
                (await db.Set<IntakeAssetEntity>().SingleAsync()).CustodyStatus = "pending";
                await db.SaveChangesAsync();
            }
            var reader = await estate.RetainedCopyPublisherAsync(
                new RetainedCopies(new() { ["staging"] = "scan as altered"u8.ToArray() }));

            await Assert.ThrowsAsync<InvalidDataException>(() => reader.OpenAsync(
                estate.Request with { BeforeCustody = true }, CancellationToken.None));
            Assert.Equal(0, estate.Box.Downloads);
        }
    }

    /// <summary>
    /// Once custody is confirmed the flag changes nothing: the confirmed copy
    /// is served, not the retained one.
    /// </summary>
    [Fact]
    public async Task IntakeAssetBeforeCustodyWithConfirmedCustodyIsServedAsAnyOtherRead()
    {
        var bytes = "scan filed to Box"u8.ToArray();
        var estate = await Estate.CreateAsync(bytes);
        await using (estate)
        {
            var reader = await estate.RetainedCopyPublisherAsync(
                new RetainedCopies(new() { ["staging"] = "a retained copy that must not be read"u8.ToArray() }));

            await using var read = await reader.OpenAsync(
                estate.Request with { BeforeCustody = true }, CancellationToken.None);

            Assert.Equal(bytes, await ReadAsync(read.Content));
            Assert.Equal(1, estate.Box.Downloads);
        }
    }

    /// <summary>
    /// A pending Case document version with a recorded pending recovery copy is
    /// served from that copy when the request asks for it with
    /// <see cref="ReadLogicalDocumentVersionRequest.PendingCopy"/>: Box is not
    /// called, no cache entry is written, and a read without the flag still
    /// refuses the pending version.
    /// </summary>
    [Fact]
    public async Task PendingDocumentVersionWithPendingCopyFlagIsServedFromItsRecoveryCopy()
    {
        var bytes = "generated report pending Box filing"u8.ToArray();
        var estate = await Estate.CreateDocumentAsync(bytes);
        await using (estate)
        {
            const string storageKey = "sha256/ab/pending-report-copy";
            await using (var db = await estate.Database.CreateContextAsync())
            {
                var version = await db.Set<DocumentVersionEntity>().SingleAsync();
                version.CustodyStatus = DocumentCustodyStatus.Pending;
                version.BoxFileId = null;
                version.BoxVersionId = null;
                version.PendingContentStorageKey = storageKey;
                await db.SaveChangesAsync();
            }
            var reader = await estate.RetainedCopyPublisherAsync(
                new RetainedCopies(new() { [storageKey] = bytes }));

            // Every other reader keeps its Confirmed-only rule.
            await Assert.ThrowsAsync<FileNotFoundException>(
                () => reader.OpenAsync(estate.Request, CancellationToken.None));

            await using var read = await reader.OpenAsync(
                estate.Request with { PendingCopy = true }, CancellationToken.None);

            Assert.Equal(bytes, await ReadAsync(read.Content));
            Assert.Equal(estate.Request.DocumentId, read.DocumentId);
            Assert.Equal(estate.Request.VersionId, read.VersionId);
            Assert.Null(read.IntakeAssetId);
            Assert.Equal(0, estate.Box.Downloads);
            Assert.Equal(0, estate.Blob.UploadCount);
            await using var check = await estate.Database.CreateContextAsync();
            Assert.False(await check.Set<DocumentContentCacheEntryEntity>().AnyAsync());
        }
    }

    /// <summary>
    /// A pending Case document version without a pending recovery copy key or
    /// whose recovery blob is missing is refused even with PendingCopy set.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("sha256/ab/missing-copy")]
    public async Task PendingDocumentVersionWithPendingCopyFlagRefusesMissingOrUnkeyedCopy(string? storageKey)
    {
        var estate = await Estate.CreateDocumentAsync("pending without copy"u8.ToArray());
        await using (estate)
        {
            await using (var db = await estate.Database.CreateContextAsync())
            {
                var version = await db.Set<DocumentVersionEntity>().SingleAsync();
                version.CustodyStatus = DocumentCustodyStatus.Pending;
                version.BoxFileId = null;
                version.BoxVersionId = null;
                version.PendingContentStorageKey = storageKey;
                await db.SaveChangesAsync();
            }
            var reader = await estate.RetainedCopyPublisherAsync(new RetainedCopies(new()));

            await Assert.ThrowsAsync<FileNotFoundException>(
                () => reader.OpenAsync(estate.Request with { PendingCopy = true }, CancellationToken.None));
            Assert.Equal(0, estate.Box.Downloads);
        }
    }

    /// <summary>
    /// A pending recovery copy whose bytes do not match the version's recorded
    /// SHA-256 and length is refused, not handed over.
    /// </summary>
    [Fact]
    public async Task PendingDocumentVersionWithPendingCopyFlagRefusesAlteredCopy()
    {
        var estate = await Estate.CreateDocumentAsync("generated report as recorded"u8.ToArray());
        await using (estate)
        {
            const string storageKey = "sha256/ab/altered-copy";
            await using (var db = await estate.Database.CreateContextAsync())
            {
                var version = await db.Set<DocumentVersionEntity>().SingleAsync();
                version.CustodyStatus = DocumentCustodyStatus.Pending;
                version.BoxFileId = null;
                version.BoxVersionId = null;
                version.PendingContentStorageKey = storageKey;
                await db.SaveChangesAsync();
            }
            var reader = await estate.RetainedCopyPublisherAsync(
                new RetainedCopies(new() { [storageKey] = "generated report as altered!"u8.ToArray() }));

            await Assert.ThrowsAsync<InvalidDataException>(
                () => reader.OpenAsync(estate.Request with { PendingCopy = true }, CancellationToken.None));
            Assert.Equal(0, estate.Box.Downloads);
        }
    }

    /// <summary>
    /// PendingCopy serves only a non-removed Pending (or Confirmed) version:
    /// Failed and logically removed versions are refused even when their
    /// pending recovery blob still holds matching bytes.
    /// </summary>
    [Theory]
    [InlineData(DocumentCustodyStatus.Failed, false)]
    [InlineData(DocumentCustodyStatus.Pending, true)]
    [InlineData(DocumentCustodyStatus.Confirmed, true)]
    public async Task PendingCopyFlagRefusesFailedAndRemovedVersions(
        DocumentCustodyStatus custodyStatus, bool logicallyRemoved)
    {
        var bytes = "refused pending copy version"u8.ToArray();
        var estate = await Estate.CreateDocumentAsync(bytes);
        await using (estate)
        {
            const string storageKey = "sha256/ab/refused-copy";
            await using (var db = await estate.Database.CreateContextAsync())
            {
                var version = await db.Set<DocumentVersionEntity>().SingleAsync();
                version.CustodyStatus = custodyStatus;
                version.IsLogicallyRemoved = logicallyRemoved;
                version.BoxFileId = null;
                version.BoxVersionId = null;
                version.PendingContentStorageKey = storageKey;
                await db.SaveChangesAsync();
            }
            var reader = await estate.RetainedCopyPublisherAsync(
                new RetainedCopies(new() { [storageKey] = bytes }));

            await Assert.ThrowsAsync<FileNotFoundException>(
                () => reader.OpenAsync(estate.Request with { PendingCopy = true }, CancellationToken.None));
            Assert.Equal(0, estate.Box.Downloads);
        }
    }

    /// <summary>
    /// Once custody is confirmed the PendingCopy flag changes nothing: the
    /// confirmed Box copy is served and cached as usual, not any pending copy.
    /// </summary>
    [Fact]
    public async Task PendingCopyFlagWithConfirmedVersionServesConfirmedCustodyAsUsual()
    {
        var bytes = "confirmed report in Box"u8.ToArray();
        var estate = await Estate.CreateDocumentAsync(bytes);
        await using (estate)
        {
            var reader = await estate.RetainedCopyPublisherAsync(
                new RetainedCopies(new() { ["sha256/ab/decoy"] = "must not be read"u8.ToArray() }));

            await using var read = await reader.OpenAsync(
                estate.Request with { PendingCopy = true }, CancellationToken.None);

            Assert.Equal(bytes, await ReadAsync(read.Content));
            Assert.Equal(1, estate.Box.Downloads);
        }
    }

    /// <summary>
    /// The offline logical reader honours PendingCopy the same way, serving a
    /// pending version from its verified recovery copy without requiring a
    /// filed copy in local custody and refusing removed or failed versions.
    /// </summary>
    [Fact]
    public async Task LocalLogicalDocumentVersionReaderServesVerifiedPendingCopy()
    {
        var bytes = "offline pending report bytes"u8.ToArray();
        var estate = await Estate.CreateDocumentAsync(bytes);
        await using (estate)
        {
            const string storageKey = "sha256/cd/local-pending-copy";
            await using (var db = await estate.Database.CreateContextAsync())
            {
                var version = await db.Set<DocumentVersionEntity>().SingleAsync();
                version.CustodyStatus = DocumentCustodyStatus.Pending;
                version.BoxFileId = null;
                version.BoxVersionId = null;
                version.PendingContentStorageKey = storageKey;
                db.Add(new DocumentOccurrenceEntity
                {
                    Id = Guid.NewGuid(),
                    CaseId = estate.Request.CaseId!.Value,
                    DocumentId = version.DocumentId,
                    VersionId = version.Id,
                    Ordinal = 1,
                    SemanticRole = DocumentSemanticRole.EngineerReport,
                    Source = DocumentSource.Generated,
                    SourceOccurrenceIdentity = "local-pending-report",
                    RecordedAtUtc = version.CreatedAtUtc,
                    OperationKey = $"local-pending:{version.Id:N}"
                });
                await db.SaveChangesAsync();
            }

            await using var scope = estate.Database.CreateAsyncScope();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            var reader = new LocalLogicalDocumentVersionReader(
                factory,
                new LocalDocumentContentStore(Path.Combine(Path.GetTempPath(), $"pegasus-local-pending-{Guid.NewGuid():N}")),
                new RetainedCopies(new() { [storageKey] = bytes }));

            await using (var read = await reader.OpenAsync(
                estate.Request with { PendingCopy = true }, CancellationToken.None))
            {
                Assert.Equal(bytes, await ReadAsync(read.Content));
                Assert.Equal(estate.Request.VersionId, read.VersionId);
            }

            await using (var db = await estate.Database.CreateContextAsync())
            {
                (await db.Set<DocumentVersionEntity>().SingleAsync()).CustodyStatus = DocumentCustodyStatus.Failed;
                await db.SaveChangesAsync();
            }

            await Assert.ThrowsAsync<FileNotFoundException>(
                () => reader.OpenAsync(estate.Request with { PendingCopy = true }, CancellationToken.None));
        }
    }

    [Fact]
    public async Task AColdDocumentReadEmitsOnlyAllowlistedCacheProviderAndVerificationPhases()
    {
        var phases = new List<string>();
        using var scope = new Activity(nameof(AColdDocumentReadEmitsOnlyAllowlistedCacheProviderAndVerificationPhases));
        scope.Start();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Pegasus.Documents",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.TraceId == scope.TraceId)
                {
                    phases.Add(activity.DisplayName);
                }
            }
        };
        ActivitySource.AddActivityListener(listener);

        var bytes = "telemetry phases"u8.ToArray();
        var estate = await Estate.CreateAsync(bytes);
        await using (estate)
        await using (var content = await estate.Reader.OpenAsync(estate.Request, CancellationToken.None))
        {
            Assert.Equal(bytes, await ReadAsync(content.Content));
        }

        Assert.Contains("document.original.cache.read", phases);
        Assert.Contains("document.provider.gate", phases);
        Assert.Contains("document.provider.read", phases);
        Assert.Contains("document.content.verify", phases);
        Assert.Contains("document.original.cache.write", phases);
        Assert.All(phases, phase => Assert.StartsWith("document.", phase, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ActiveReadLeasePreventsCleanupAndCorruptWarmBytesAreRefused()
    {
        var bytes = "race cache bytes"u8.ToArray();
        var estate = await Estate.CreateAsync(bytes);
        await using (estate)
        {
            await using (var cold = await estate.Reader.OpenAsync(estate.Request, CancellationToken.None))
            {
                _ = await ReadAsync(cold.Content);
            }
            await using (var db = await estate.Database.CreateContextAsync())
            {
                var entry = await db.Set<DocumentContentCacheEntryEntity>().SingleAsync();
                entry.ExpiresAtUtc = estate.Clock.GetUtcNow().AddMinutes(-1);
                entry.ReadLeaseExpiresAtUtc = estate.Clock.GetUtcNow().AddMinutes(1);
                await db.SaveChangesAsync();
            }
            var cleanup = await estate.Reader.ExecuteAsync(10, CancellationToken.None);
            Assert.Equal(0, cleanup.Candidates);
            Assert.Equal(0, estate.Blob.DeleteCount);
            await using (var db = await estate.Database.CreateContextAsync())
            {
                var entry = await db.Set<DocumentContentCacheEntryEntity>().SingleAsync();
                entry.ExpiresAtUtc = estate.Clock.GetUtcNow().AddMinutes(1);
                await db.SaveChangesAsync();
            }
            // A claimed entry is never served from the cache, whatever its
            // expiry says: the read goes to Box.
            await using (var claimed = await estate.Reader.OpenAsync(
                             estate.Request,
                             CancellationToken.None))
            {
                Assert.Equal(bytes, await ReadAsync(claimed.Content));
            }
            Assert.Equal(2, estate.Box.Downloads);

            await using (var db = await estate.Database.CreateContextAsync())
            {
                var entry = await db.Set<DocumentContentCacheEntryEntity>().SingleAsync();
                entry.ExpiresAtUtc = estate.Clock.GetUtcNow().AddHours(1);
                entry.ReadLeaseExpiresAtUtc = null;
                await db.SaveChangesAsync();
            }
            estate.Blob.Content = "corrupt"u8.ToArray();
            await Assert.ThrowsAsync<InvalidDataException>(
                () => estate.Reader.OpenAsync(estate.Request, CancellationToken.None));
        }
    }

    [Fact]
    public async Task CleanupRemovesSqlEntryWhenBlobIsAlreadyMissing()
    {
        var estate = await Estate.CreateAsync("missing cache"u8.ToArray());
        await using (estate)
        {
            await using (var cold = await estate.Reader.OpenAsync(estate.Request, CancellationToken.None))
            {
                _ = await ReadAsync(cold.Content);
            }
            await using (var db = await estate.Database.CreateContextAsync())
            {
                var entry = await db.Set<DocumentContentCacheEntryEntity>().SingleAsync();
                entry.ExpiresAtUtc = estate.Clock.GetUtcNow().AddMinutes(-1);
                await db.SaveChangesAsync();
            }
            estate.Blob.DeleteResult = false;

            var result = await estate.Reader.ExecuteAsync(10, CancellationToken.None);

            Assert.Equal(1, result.Deleted);
            await using var verify = await estate.Database.CreateContextAsync();
            Assert.Empty(await verify.Set<DocumentContentCacheEntryEntity>().ToArrayAsync());
        }
    }

    [Fact]
    public async Task MissingBlobRepublishedDuringActiveReadLeaseRecordsCompletedAccess()
    {
        var bytes = "republished under read lease"u8.ToArray();
        var estate = await Estate.CreateAsync(bytes);
        await using (estate)
        {
            await using (var cold = await estate.Reader.OpenAsync(estate.Request, default))
            {
                _ = await ReadAsync(cold.Content);
            }
            await using (var db = await estate.Database.CreateContextAsync())
            {
                var entry = await db.Set<DocumentContentCacheEntryEntity>().SingleAsync();
                entry.ExpiresAtUtc = estate.Clock.GetUtcNow().AddHours(1);
                entry.ReadLeaseExpiresAtUtc = estate.Clock.GetUtcNow().AddMinutes(1);
                await db.SaveChangesAsync();
            }
            estate.Blob.Content = null;
            estate.Blob.MissingContentIsNotFound = true;

            await using var republished = await estate.Reader.OpenAsync(estate.Request, default);
            Assert.Equal(bytes, await ReadAsync(republished.Content));
            Assert.Equal(2, estate.Box.Downloads);
            await using var verify = await estate.Database.CreateContextAsync();
            Assert.Equal(
                estate.Clock.GetUtcNow().AddDays(14),
                (await verify.Set<DocumentContentCacheEntryEntity>().SingleAsync()).ExpiresAtUtc);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CleanupPreconditionConflictReleasesClaimAndRecordsBoundedFailure(bool corruptReplacement)
    {
        var estate = await Estate.CreateAsync("cleanup conflict"u8.ToArray());
        await using (estate)
        {
            await using (var cold = await estate.Reader.OpenAsync(estate.Request, default))
            {
                _ = await ReadAsync(cold.Content);
            }
            await using (var db = await estate.Database.CreateContextAsync())
            {
                (await db.Set<DocumentContentCacheEntryEntity>().SingleAsync()).ExpiresAtUtc =
                    estate.Clock.GetUtcNow().AddMinutes(-1);
                await db.SaveChangesAsync();
            }
            estate.Blob.DeletePreconditionFails = true;
            estate.Blob.ReplaceContent(corruptReplacement ? "changed replacement"u8.ToArray() : estate.Blob.Content!);

            var result = await estate.Reader.ExecuteAsync(10, default);

            Assert.Equal(1, result.Failures);
            Assert.Equal(0, result.Deleted);
            await using var verify = await estate.Database.CreateContextAsync();
            var retained = await verify.Set<DocumentContentCacheEntryEntity>().SingleAsync();
            Assert.Null(retained.ReadLeaseExpiresAtUtc);
            Assert.Equal("RequestFailedException:412", retained.LastCleanupOutcome);
            Assert.Equal(corruptReplacement ? "\"1\"" : "\"2\"", retained.ETag);
            estate.Blob.DeletePreconditionFails = false;
            var retry = await estate.Reader.ExecuteAsync(10, default);
            Assert.Equal(corruptReplacement ? 0 : 1, retry.Deleted);
            Assert.Equal(corruptReplacement ? 1 : 0, retry.Failures);
        }
    }

    [Fact]
    public async Task ConcurrentColdMissesConvergeOnOneVerifiedCacheEntry()
    {
        var bytes = "concurrent cache miss"u8.ToArray();
        var estate = await Estate.CreateAsync(bytes);
        await using (estate)
        {
            var firstTask = estate.Reader.OpenAsync(estate.Request, default);
            var secondTask = estate.Reader.OpenAsync(estate.Request, default);
            var opened = await Task.WhenAll(firstTask, secondTask);
            await using var first = opened[0];
            await using var second = opened[1];

            Assert.Equal(bytes, await ReadAsync(first.Content));
            Assert.Equal(bytes, await ReadAsync(second.Content));
            await using var db = await estate.Database.CreateContextAsync();
            Assert.Single(await db.Set<DocumentContentCacheEntryEntity>().ToArrayAsync());
            Assert.Equal(1, estate.Blob.UploadCount);
        }
    }

    [Fact]
    public async Task CancelledThumbnailWaiterDoesNotFetchWhileTheCurrentVariantRenders()
    {
        var sourceBytes = TransparentPng(width: 960, height: 480);
        var estate = await Estate.CreateDocumentAsync(sourceBytes);
        await using (estate)
        {
            await using var scope = estate.Database.CreateAsyncScope();
            var cache = new DocumentThumbnailCache(
                scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
                new CacheContainer(estate.Blob),
                estate.Clock);
            var source = new GatedThumbnailSource(sourceBytes);
            var reader = new CaseDocumentThumbnailReader(source, cache);
            var request = new CaseDocumentThumbnailRequest(
                estate.Request.Actor,
                estate.Request.CaseId!.Value,
                estate.Request.DocumentId!.Value,
                estate.Request.VersionId!.Value,
                estate.Request.ExpectedSha256,
                sourceBytes.LongLength,
                "image/png");

            using var renderScope = new Activity(nameof(CancelledThumbnailWaiterDoesNotFetchWhileTheCurrentVariantRenders));
            renderScope.Start();
            var secondGateEntry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var renderGateStarts = 0;
            using var listener = new ActivityListener
            {
                ShouldListenTo = activitySource => activitySource.Name == "Pegasus.Documents",
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStarted = activity =>
                {
                    if (activity.TraceId == renderScope.TraceId
                        && activity.DisplayName == "document.thumbnail.render.gate"
                        && Interlocked.Increment(ref renderGateStarts) == 1)
                    {
                        secondGateEntry.TrySetResult();
                    }
                }
            };
            ActivitySource.AddActivityListener(listener);

            var first = reader.OpenAsync(request, CancellationToken.None);
            await source.FirstRead.WaitAsync(TimeSpan.FromSeconds(30));
            try
            {
                using var cancellation = new CancellationTokenSource();
                var second = reader.OpenAsync(request, cancellation.Token);
                await secondGateEntry.Task.WaitAsync(TimeSpan.FromSeconds(30));
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
                Assert.Equal(1, source.Reads);
            }
            finally
            {
                source.Release();
            }

            await using var firstThumbnail = Assert.IsType<CaseDocumentThumbnail>(await first);
            // The first view's cache write follows its answer; a later view waits for
            // the write and finds the copy.
            await using var cachedThumbnail = Assert.IsType<CaseDocumentThumbnail>(
                await reader.OpenAsync(request, CancellationToken.None));
            Assert.Equal(1, estate.Blob.UploadCount);
            Assert.Equal(1, source.Reads);
            await using var db = await estate.Database.CreateContextAsync();
            var entry = Assert.Single(await db.Set<DocumentContentCacheEntryEntity>().ToArrayAsync());
            Assert.Equal(
                CaseDocumentThumbnails.VariantToken(CaseAssetRotation.None, null),
                entry.Variant);
        }
    }

    [Fact]
    public async Task ConcurrentSuccessfulThumbnailMissesFetchAndRenderOneCurrentVariant()
    {
        var sourceBytes = TransparentPng(width: 960, height: 480);
        var estate = await Estate.CreateDocumentAsync(sourceBytes);
        await using (estate)
        {
            await using var scope = estate.Database.CreateAsyncScope();
            var cache = new DocumentThumbnailCache(
                scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
                new CacheContainer(estate.Blob),
                estate.Clock);
            var source = new GatedThumbnailSource(sourceBytes);
            var reader = new CaseDocumentThumbnailReader(source, cache);
            var request = new CaseDocumentThumbnailRequest(
                estate.Request.Actor,
                estate.Request.CaseId!.Value,
                estate.Request.DocumentId!.Value,
                estate.Request.VersionId!.Value,
                estate.Request.ExpectedSha256,
                sourceBytes.LongLength,
                "image/png");

            using var renderScope = new Activity(nameof(ConcurrentSuccessfulThumbnailMissesFetchAndRenderOneCurrentVariant));
            renderScope.Start();
            var secondGateEntry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var renderGateStarts = 0;
            using var listener = new ActivityListener
            {
                ShouldListenTo = activitySource => activitySource.Name == "Pegasus.Documents",
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStarted = activity =>
                {
                    if (activity.TraceId == renderScope.TraceId
                        && activity.DisplayName == "document.thumbnail.render.gate"
                        && Interlocked.Increment(ref renderGateStarts) == 1)
                    {
                        secondGateEntry.TrySetResult();
                    }
                }
            };
            ActivitySource.AddActivityListener(listener);

            var first = reader.OpenAsync(request, CancellationToken.None);
            await source.FirstRead.WaitAsync(TimeSpan.FromSeconds(30));
            var second = reader.OpenAsync(request, CancellationToken.None);
            try
            {
                await secondGateEntry.Task.WaitAsync(TimeSpan.FromSeconds(30));
                source.Release();
                await using var firstThumbnail = Assert.IsType<CaseDocumentThumbnail>(await first);
                await using var secondThumbnail = Assert.IsType<CaseDocumentThumbnail>(await second);
            }
            finally
            {
                source.Release();
            }

            Assert.Equal(1, source.Reads);
            Assert.Equal(1, estate.Blob.UploadCount);
            await using var db = await estate.Database.CreateContextAsync();
            var entry = Assert.Single(await db.Set<DocumentContentCacheEntryEntity>().ToArrayAsync());
            Assert.Equal(
                CaseDocumentThumbnails.VariantToken(CaseAssetRotation.None, null),
                entry.Variant);
        }
    }

    /// <summary>
    /// A viewer's first view is answered as soon as the rendering exists: its
    /// cache write follows, the render gate stays held until the write ends,
    /// and a second view waits at the gate and reads the copy the write made
    /// instead of rendering again.
    /// </summary>
    [Fact]
    public async Task TheFirstViewIsAnsweredBeforeItsCacheWriteEndsAndASecondViewReadsTheCopyItMakes()
    {
        var sourceBytes = TransparentPng(width: 960, height: 480);
        var estate = await Estate.CreateDocumentAsync(sourceBytes);
        await using (estate)
        {
            await using var scope = estate.Database.CreateAsyncScope();
            var cache = new DocumentThumbnailCache(
                scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
                new CacheContainer(estate.Blob),
                estate.Clock);
            var source = new ImmediateSource(sourceBytes);
            var reader = new CaseDocumentThumbnailReader(source, cache);
            var request = new CaseDocumentThumbnailRequest(
                estate.Request.Actor,
                estate.Request.CaseId!.Value,
                estate.Request.DocumentId!.Value,
                estate.Request.VersionId!.Value,
                estate.Request.ExpectedSha256,
                sourceBytes.LongLength,
                "image/png");
            var writeReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            estate.Blob.OnUpload = async () =>
            {
                writeReached.TrySetResult();
                await releaseWrite.Task;
            };

            using var renderScope = new Activity(nameof(TheFirstViewIsAnsweredBeforeItsCacheWriteEndsAndASecondViewReadsTheCopyItMakes));
            renderScope.Start();
            var secondGateEntry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var listener = new ActivityListener
            {
                ShouldListenTo = activitySource => activitySource.Name == "Pegasus.Documents",
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStarted = activity =>
                {
                    if (activity.TraceId == renderScope.TraceId
                        && activity.DisplayName == "document.thumbnail.render.gate")
                    {
                        secondGateEntry.TrySetResult();
                    }
                }
            };
            ActivitySource.AddActivityListener(listener);

            Task<CaseDocumentThumbnail?> second;
            try
            {
                await using var first = Assert.IsType<CaseDocumentThumbnail>(
                    await reader.OpenAsync(request, CancellationToken.None));
                Assert.Equal(CaseDocumentThumbnails.MediaType, first.MediaType);
                await writeReached.Task.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.Equal(0, estate.Blob.UploadCount);

                second = reader.OpenAsync(request, CancellationToken.None);
                await secondGateEntry.Task.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.False(second.IsCompleted);
            }
            finally
            {
                releaseWrite.TrySetResult();
            }

            await using var cached = Assert.IsType<CaseDocumentThumbnail>(await second);
            Assert.Single(source.Actors);
            Assert.Equal(1, estate.Blob.UploadCount);
        }
    }

    /// <summary>
    /// A Word document is viewed as Box's PDF representation of its stored
    /// version. The first view asks Box for it; the next is answered from the
    /// cache's own rendition variant without a single Box request.
    /// </summary>
    [Fact]
    public async Task AWordDocumentIsViewedAsBoxsPdfAndTheNextViewIsAnsweredFromTheCache()
    {
        var word = "a Word letter as filed"u8.ToArray();
        var estate = await Estate.CreateDocumentAsync(word, IntakeUploadFilePolicy.DocMediaType);
        await using (estate)
        {
            var box = WordRepresentationBox();
            await using var scope = estate.Database.CreateAsyncScope();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            var reader = new CaseDocumentPdfRenditionReader(
                PdfRepresentationStore(estate, factory, box),
                new DocumentThumbnailCache(factory, new CacheContainer(estate.Blob), estate.Clock));
            var preview = WordPreview(estate, IntakeUploadFilePolicy.DocMediaType, "letter.doc");

            Assert.Equal(box.Rendering, await reader.RenderAsync(estate.Request.Actor, preview, CancellationToken.None));
            Assert.Equal(1, box.CountOf(ScriptedBoxRequestKind.RepresentationContent));
            var asked = box.Requests.Count;

            // The second view waits for the first view's write and reads its copy.
            Assert.Equal(box.Rendering, await reader.RenderAsync(estate.Request.Actor, preview, CancellationToken.None));
            Assert.Equal(asked, box.Requests.Count);
            Assert.Equal(1, estate.Blob.UploadCount);
            await using var db = await estate.Database.CreateContextAsync();
            var entry = Assert.Single(await db.Set<DocumentContentCacheEntryEntity>().ToArrayAsync());
            Assert.Equal(CaseDocumentPreviews.RenditionVariant, entry.Variant);
            Assert.Equal(estate.Request.VersionId, entry.DocumentVersionId);
        }
    }

    /// <summary>
    /// A mailed Word attachment often arrives as <c>application/octet-stream</c>
    /// and is known by its name; anything that is not a Word document has no
    /// rendering and costs Box nothing.
    /// </summary>
    [Fact]
    public async Task AnOctetStreamWordFileIsRenderedAndPlainTextAsksBoxNothing()
    {
        var word = "a Word letter mailed as octet-stream"u8.ToArray();
        var estate = await Estate.CreateDocumentAsync(word);
        await using (estate)
        {
            var box = WordRepresentationBox();
            await using var scope = estate.Database.CreateAsyncScope();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            var reader = new CaseDocumentPdfRenditionReader(
                PdfRepresentationStore(estate, factory, box),
                new DocumentThumbnailCache(factory, new CacheContainer(estate.Blob), estate.Clock));

            Assert.Null(await reader.RenderAsync(
                estate.Request.Actor, WordPreview(estate, "text/plain", "notes.txt"), CancellationToken.None));
            Assert.Empty(box.Requests);

            var mailed = WordPreview(estate, "application/octet-stream", "letter.docx");
            Assert.Equal(box.Rendering, await reader.RenderAsync(estate.Request.Actor, mailed, CancellationToken.None));
            // The second view waits for the first view's write and reads its copy.
            Assert.Equal(box.Rendering, await reader.RenderAsync(estate.Request.Actor, mailed, CancellationToken.None));
            Assert.Equal(1, box.CountOf(ScriptedBoxRequestKind.RepresentationContent));
            Assert.Equal(1, estate.Blob.UploadCount);
        }
    }

    [Fact]
    public async Task ARepresentationThatIsNotAPdfIsNeitherServedNorCached()
    {
        var word = "a Word letter Box answers wrongly for"u8.ToArray();
        var estate = await Estate.CreateDocumentAsync(word, IntakeUploadFilePolicy.DocMediaType);
        await using (estate)
        {
            var box = WordRepresentationBox();
            box.Rendering = "<html>not a pdf</html>"u8.ToArray();
            await using var scope = estate.Database.CreateAsyncScope();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            var reader = new CaseDocumentPdfRenditionReader(
                PdfRepresentationStore(estate, factory, box),
                new DocumentThumbnailCache(factory, new CacheContainer(estate.Blob), estate.Clock));

            Assert.Null(await reader.RenderAsync(
                estate.Request.Actor,
                WordPreview(estate, IntakeUploadFilePolicy.DocMediaType, "letter.doc"),
                CancellationToken.None));

            Assert.Equal(1, box.CountOf(ScriptedBoxRequestKind.RepresentationContent));
            Assert.Equal(0, estate.Blob.UploadAttempts);
            await using var db = await estate.Database.CreateContextAsync();
            Assert.Empty(await db.Set<DocumentContentCacheEntryEntity>().ToArrayAsync());
        }
    }

    /// <summary>
    /// A Word document's PDF rendering is kept, unviewed, as long as a plain
    /// thumbnail: thirty days from its last view.
    /// </summary>
    [Fact]
    public async Task AWordDocumentsPdfIsKeptThirtyDaysFromItsLastView()
    {
        var word = "a Word letter kept as a PDF"u8.ToArray();
        var estate = await Estate.CreateDocumentAsync(word, IntakeUploadFilePolicy.DocMediaType);
        await using (estate)
        {
            var box = WordRepresentationBox();
            await using var scope = estate.Database.CreateAsyncScope();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            var cache = new DocumentThumbnailCache(factory, new CacheContainer(estate.Blob), estate.Clock);
            var reader = new CaseDocumentPdfRenditionReader(PdfRepresentationStore(estate, factory, box), cache);
            var preview = WordPreview(estate, IntakeUploadFilePolicy.DocMediaType, "letter.doc");
            var versionId = estate.Request.VersionId!.Value;

            Assert.NotNull(await reader.RenderAsync(estate.Request.Actor, preview, CancellationToken.None));
            // The second view waits for the first view's write, so the entry exists.
            Assert.NotNull(await reader.RenderAsync(estate.Request.Actor, preview, CancellationToken.None));
            Assert.Equal(estate.Clock.GetUtcNow().Add(DocumentThumbnailCache.PlainIdleLifetime), await ExpiryAsync(estate));

            estate.Clock.Advance(TimeSpan.FromHours(5));
            Assert.Equal(
                box.Rendering,
                await cache.TryReadAsync(
                    estate.Request.Actor, versionId, CaseDocumentPreviews.RenditionVariant, CancellationToken.None));
            Assert.Equal(estate.Clock.GetUtcNow().Add(DocumentThumbnailCache.PlainIdleLifetime), await ExpiryAsync(estate));

            estate.Clock.Advance(DocumentThumbnailCache.PlainIdleLifetime);
            Assert.Null(await cache.TryReadAsync(
                estate.Request.Actor, versionId, CaseDocumentPreviews.RenditionVariant, CancellationToken.None));
        }
    }

    /// <summary>
    /// Two first views of one Word document at once ask Box for its PDF once:
    /// the second waits at the render gate and reads the copy the first made.
    /// </summary>
    [Fact]
    public async Task ConcurrentFirstViewsOfAWordDocumentAskBoxForItsPdfOnce()
    {
        var word = "a Word letter two engineers open at once"u8.ToArray();
        var estate = await Estate.CreateDocumentAsync(word, IntakeUploadFilePolicy.DocxMediaType);
        await using (estate)
        {
            var box = WordRepresentationBox();
            box.HoldMetadata = true;
            await using var scope = estate.Database.CreateAsyncScope();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            var reader = new CaseDocumentPdfRenditionReader(
                PdfRepresentationStore(estate, factory, box),
                new DocumentThumbnailCache(factory, new CacheContainer(estate.Blob), estate.Clock));
            var preview = WordPreview(estate, IntakeUploadFilePolicy.DocxMediaType, "letter.docx");

            using var renderScope = new Activity(nameof(ConcurrentFirstViewsOfAWordDocumentAskBoxForItsPdfOnce));
            renderScope.Start();
            var secondGateEntry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var listener = new ActivityListener
            {
                ShouldListenTo = activitySource => activitySource.Name == "Pegasus.Documents",
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStarted = activity =>
                {
                    if (activity.TraceId == renderScope.TraceId
                        && activity.DisplayName == "document.rendition.render.gate")
                    {
                        secondGateEntry.TrySetResult();
                    }
                }
            };
            ActivitySource.AddActivityListener(listener);

            var first = reader.RenderAsync(estate.Request.Actor, preview, CancellationToken.None);
            Task<byte[]?> second;
            try
            {
                await box.MetadataReached.WaitAsync(TimeSpan.FromSeconds(30));
                second = reader.RenderAsync(estate.Request.Actor, preview, CancellationToken.None);
                await secondGateEntry.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
            finally
            {
                box.ReleaseMetadata();
            }

            Assert.Equal(box.Rendering, await first);
            Assert.Equal(box.Rendering, await second);
            Assert.Equal(1, box.CountOf(ScriptedBoxRequestKind.FileMetadata));
            Assert.Equal(1, box.CountOf(ScriptedBoxRequestKind.RepresentationContent));
            Assert.Equal(1, estate.Blob.UploadCount);
        }
    }

    /// <summary>The Box the estate's Word version is filed in, with Box's PDF of it.</summary>
    private static ScriptedPdfRepresentationBox WordRepresentationBox() =>
        new("405543781910", "holding", "box-file-1", "box-version-1");

    /// <summary>A store over the estate's database and cache blob that asks the given Box.</summary>
    private static CachedDocumentContentStore PdfRepresentationStore(
        Estate estate,
        IDbContextFactory<PegasusDbContext> factory,
        ScriptedPdfRepresentationBox box) =>
        new(
            factory,
            new CacheContainer(estate.Blob),
            new BoxContentClient(BoxOptions(), new HttpClient(box), new Header(), estate.Clock, TimeProviderMemoryCache.Create(estate.Clock)),
            estate.Clock);

    private static CaseDocumentPreview WordPreview(Estate estate, string mediaType, string fileName) =>
        new(
            estate.Request.CaseId!.Value,
            Guid.NewGuid(),
            estate.Request.DocumentId!.Value,
            estate.Request.VersionId!.Value,
            fileName,
            mediaType,
            estate.Request.ExpectedContentLength,
            estate.Request.ExpectedSha256,
            DocumentCustodyStatus.Confirmed);

    [Fact]
    public async Task PlainThumbnailScalesAnOrientedLargeJpegToTheDisplayed480PixelEdge()
    {
        var sourceBytes = JpegWithOrientation(width: 960, height: 640, orientation: 6);
        using var source = new MemoryStream(sourceBytes, writable: false);

        var rendered = await ImageThumbnailRendering.TryRenderAsync(
            source,
            sourceBytes.LongLength,
            CaseAssetRotation.None,
            CaseAssetCrop.Full,
            CancellationToken.None);

        Assert.NotNull(rendered);
        using var thumbnail = SKBitmap.Decode(rendered);
        Assert.NotNull(thumbnail);
        Assert.Equal(320, thumbnail.Width);
        Assert.Equal(CaseDocumentThumbnails.LongestEdge, thumbnail.Height);
        AssertColorClose(thumbnail.GetPixel(80, 120), SKColors.Blue);
        AssertColorClose(thumbnail.GetPixel(240, 120), SKColors.Red);
        AssertColorClose(thumbnail.GetPixel(80, 360), SKColors.Yellow);
        AssertColorClose(thumbnail.GetPixel(240, 360), SKColors.Green);
    }

    [Fact]
    public async Task PlainThumbnailScalesTransparentPixelsOntoWhite()
    {
        var sourceBytes = TransparentPng(width: 960, height: 480);
        using var source = new MemoryStream(sourceBytes, writable: false);

        var rendered = await ImageThumbnailRendering.TryRenderAsync(
            source,
            sourceBytes.LongLength,
            CaseAssetRotation.None,
            CaseAssetCrop.Full,
            CancellationToken.None);

        Assert.NotNull(rendered);
        using var thumbnail = SKBitmap.Decode(rendered);
        Assert.NotNull(thumbnail);
        Assert.Equal(CaseDocumentThumbnails.LongestEdge, thumbnail.Width);
        Assert.Equal(240, thumbnail.Height);
        var pixel = thumbnail.GetPixel(240, 120);
        Assert.InRange(pixel.Red, 250, byte.MaxValue);
        Assert.InRange(pixel.Green, 250, byte.MaxValue);
        Assert.InRange(pixel.Blue, 250, byte.MaxValue);
        Assert.Equal(byte.MaxValue, pixel.Alpha);
    }

    [Fact]
    public async Task MalformedAndOversizedThumbnailSourcesAreNotDecoded()
    {
        using var malformed = new MemoryStream("not an image"u8.ToArray(), writable: false);
        using var oversized = new MemoryStream();

        Assert.Null(await ImageThumbnailRendering.TryRenderAsync(
            malformed,
            malformed.Length,
            CaseAssetRotation.None,
            CaseAssetCrop.Full,
            CancellationToken.None));
        Assert.Null(await ImageThumbnailRendering.TryRenderAsync(
            oversized,
            32L * 1024 * 1024 + 1,
            CaseAssetRotation.None,
            CaseAssetCrop.Full,
            CancellationToken.None));
    }

    [Fact]
    public async Task CancelledThumbnailSourceReadPropagatesCancellation()
    {
        var sourceBytes = JpegWithOrientation(width: 960, height: 640, orientation: 1);
        using var cancellation = new CancellationTokenSource();
        using var source = new CancellingReadStream(sourceBytes, cancellation);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ImageThumbnailRendering.TryRenderAsync(
                source,
                sourceBytes.LongLength,
                CaseAssetRotation.None,
                CaseAssetCrop.Full,
                cancellation.Token));
    }

    // The codec reads the source stream where it is, so the render makes no full-size copy
    // of it. This renders the same bytes the way the code did before, copied whole into
    // native data first, and requires identical thumbnail bytes from a memory stream and
    // from the temporary file-backed stream the content store hands the renderer.
    [Fact]
    public async Task PlainThumbnailBytesAreTheRenderOfTheSourceDecodedFromACopy()
    {
        foreach (var sourceBytes in new[] { JpegWithOrientation(960, 640, 6), TransparentPng(960, 480) })
        {
            var expected = ReferenceThumbnail(sourceBytes);

            using var memory = new MemoryStream(sourceBytes, writable: false);
            Assert.Equal(
                expected,
                await ImageThumbnailRendering.TryRenderAsync(memory, sourceBytes.LongLength, CaseAssetRotation.None, CaseAssetCrop.Full, CancellationToken.None));

            var path = Path.Combine(Path.GetTempPath(), $"pegasus-thumbnail-test-{Guid.NewGuid():N}.tmp");
            await using var file = new FileStream(
                path,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.Read,
                4096,
                FileOptions.Asynchronous | FileOptions.DeleteOnClose);
            await file.WriteAsync(sourceBytes);
            file.Position = 0;
            Assert.Equal(
                expected,
                await ImageThumbnailRendering.TryRenderAsync(file, sourceBytes.LongLength, CaseAssetRotation.None, CaseAssetCrop.Full, CancellationToken.None));
        }
    }

    [Fact]
    public async Task PreparedThumbnailReadsTheSourceStreamInPlace()
    {
        var sourceBytes = JpegWithOrientation(width: 960, height: 640, orientation: 1);
        using var source = new MemoryStream(sourceBytes, writable: false);

        var rendered = await ImageThumbnailRendering.TryRenderAsync(
            source,
            sourceBytes.LongLength,
            CaseAssetRotation.Clockwise90,
            CaseAssetCrop.Full,
            CancellationToken.None);

        Assert.NotNull(rendered);
        using var thumbnail = SKBitmap.Decode(rendered);
        Assert.NotNull(thumbnail);
        Assert.Equal(320, thumbnail.Width);
        Assert.Equal(CaseDocumentThumbnails.LongestEdge, thumbnail.Height);
        AssertColorClose(thumbnail.GetPixel(80, 120), SKColors.Blue);
        AssertColorClose(thumbnail.GetPixel(240, 120), SKColors.Red);
        AssertColorClose(thumbnail.GetPixel(80, 360), SKColors.Yellow);
        AssertColorClose(thumbnail.GetPixel(240, 360), SKColors.Green);
    }

    [Fact]
    public async Task ThumbnailRenderLeavesTheCallersStreamOpenAndAStreamThatCannotSeekIsRefused()
    {
        var sourceBytes = JpegWithOrientation(width: 960, height: 640, orientation: 1);
        using var source = new MemoryStream(sourceBytes, writable: false);

        Assert.NotNull(await ImageThumbnailRendering.TryRenderAsync(
            source,
            sourceBytes.LongLength,
            CaseAssetRotation.None,
            CaseAssetCrop.Full,
            CancellationToken.None));

        Assert.True(source.CanRead);
        source.Position = 0;
        Assert.Equal(sourceBytes[0], source.ReadByte());

        await using var forwardOnly = new System.IO.Compression.DeflateStream(
            Stream.Null,
            System.IO.Compression.CompressionMode.Compress);
        await Assert.ThrowsAsync<ArgumentException>(() => ImageThumbnailRendering.TryRenderAsync(
            forwardOnly,
            sourceBytes.LongLength,
            CaseAssetRotation.None,
            CaseAssetCrop.Full,
            CancellationToken.None));
    }

    [Fact]
    public async Task VerifiedBlobFromInterruptedPublishIsAdoptedOnRetry()
    {
        var bytes = "interrupted cache publish"u8.ToArray();
        var estate = await Estate.CreateAsync(bytes);
        await using (estate)
        {
            estate.Blob.Content = bytes;

            await using var opened = await estate.Reader.OpenAsync(estate.Request, default);

            Assert.Equal(bytes, await ReadAsync(opened.Content));
            Assert.Equal(0, estate.Blob.UploadCount);
            // A publish that lost the race verifies the winner's object with a HEAD.
            Assert.Equal(1, estate.Blob.PropertiesReads);
            await using var db = await estate.Database.CreateContextAsync();
            Assert.Single(await db.Set<DocumentContentCacheEntryEntity>().ToArrayAsync());
        }
    }

    [Fact]
    public async Task SevenDecimalCropVariantWarmsAndExpiresAsItsOwnCacheEntry()
    {
        var estate = await Estate.CreateDocumentAsync("prepared thumbnail"u8.ToArray());
        await using (estate)
        {
            var versionId = estate.Request.VersionId!.Value;
            var variant = CaseDocumentThumbnails.VariantToken(
                CaseAssetRotation.None,
                new CaseAssetCrop(0.1234567m, 0.1234567m, 0.1234567m, 0.1234567m));
            var rendering = "prepared thumbnail rendering"u8.ToArray();
            await using var scope = estate.Database.CreateAsyncScope();
            var cache = new DocumentThumbnailCache(
                scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
                new CacheContainer(estate.Blob),
                estate.Clock);

            await cache.WriteAsync(versionId, variant, rendering, CancellationToken.None);
            estate.Clock.Advance(TimeSpan.FromHours(5));

            var commands = new SqlStatementCounter();
            var countedCache = new DocumentThumbnailCache(
                new PooledDbContextFactory<PegasusDbContext>(
                    new DbContextOptionsBuilder<PegasusDbContext>()
                        .UseSqlServer(estate.Database.ConnectionString)
                        .AddInterceptors(commands)
                        .Options),
                new CacheContainer(estate.Blob),
                estate.Clock);

            Assert.Equal(
                rendering,
                await countedCache.TryReadAsync(estate.Request.Actor, versionId, variant, CancellationToken.None));
            Assert.True(commands.Count <= 2, commands.Describe());
            await using (var db = await estate.Database.CreateContextAsync())
            {
                var entry = await db.Set<DocumentContentCacheEntryEntity>().SingleAsync();
                Assert.Equal(variant, entry.Variant);
                Assert.Equal(estate.Clock.GetUtcNow().AddHours(24), entry.ExpiresAtUtc);
            }

            estate.Clock.Advance(TimeSpan.FromHours(24));
            Assert.Null(await cache.TryReadAsync(estate.Request.Actor, versionId, variant, CancellationToken.None));
        }
    }

    [Fact]
    public async Task ColdProviderFailureDoesNotPublishCacheState()
    {
        var estate = await Estate.CreateAsync("cold provider failure"u8.ToArray());
        await using (estate)
        {
            estate.Box.Unavailable = true;

            await Assert.ThrowsAnyAsync<Exception>(
                () => estate.Reader.OpenAsync(estate.Request, default));

            Assert.Null(estate.Blob.Content);
            await using var db = await estate.Database.CreateContextAsync();
            Assert.Empty(await db.Set<DocumentContentCacheEntryEntity>().ToArrayAsync());
        }
    }

    /// <summary>
    /// A miss hashes the download as it is written, so the temporary file the
    /// caller reads is the download's own file. There is no second copy of it.
    /// </summary>
    [Fact]
    public async Task AColdMissServesTheDownloadsOwnVerifiedTemporaryFile()
    {
        var bytes = "one temporary copy"u8.ToArray();
        var estate = await Estate.CreateAsync(bytes);
        await using (estate)
        {
            await using var cold = await estate.Reader.OpenAsync(estate.Request, CancellationToken.None);

            var file = Assert.IsType<FileStream>(cold.Content);
            Assert.StartsWith("pegasus-box-version-", Path.GetFileName(file.Name), StringComparison.Ordinal);
            Assert.Equal(bytes, await ReadAsync(cold.Content));
            Assert.Equal(1, estate.Box.Downloads);
            Assert.Equal(bytes, estate.Blob.Content);
        }
    }

    /// <summary>
    /// The check that moved into the download is the same check: a length or a
    /// hash that is not the recorded one is refused, nothing is published, and
    /// the temporary file the download wrote is gone.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task AColdMissWhoseContentDoesNotVerifyIsRefusedAndLeavesNoTemporaryFile(int lengthDifference)
    {
        var recorded = "recorded content"u8.ToArray();
        var tampered = Encoding.UTF8.GetBytes(
            Guid.NewGuid().ToString("N")[..(recorded.Length + lengthDifference)]);
        var estate = await Estate.CreateAsync(recorded);
        await using (estate)
        {
            estate.Box.Serve(tampered);

            await Assert.ThrowsAsync<InvalidDataException>(
                () => estate.Reader.OpenAsync(estate.Request, CancellationToken.None));

            Assert.Equal(1, estate.Box.Downloads);
            Assert.Null(estate.Blob.Content);
            await using var db = await estate.Database.CreateContextAsync();
            Assert.Empty(await db.Set<DocumentContentCacheEntryEntity>().ToArrayAsync());
            Assert.Empty(TemporaryFilesHolding(tampered));
        }
    }

    /// <summary>
    /// The temporary files, if any, that still hold these exact bytes. Other
    /// tests write temporary files of their own at the same time, so a file is
    /// this test's only when it holds this test's unique content.
    /// </summary>
    private static string[] TemporaryFilesHolding(byte[] marker)
    {
        var holding = new List<string>();
        foreach (var path in Directory.EnumerateFiles(Path.GetTempPath(), "pegasus-*.tmp"))
        {
            try
            {
                using var stream = new FileStream(
                    path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                if (buffer.ToArray().AsSpan().IndexOf(marker) >= 0)
                {
                    holding.Add(path);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Another test's file, gone or in use: not this test's.
            }
        }
        return [.. holding];
    }

    [Fact]
    public async Task LogicallyRemovedVersionCannotUsePreviouslyWarmContent()
    {
        var bytes = "removed document version"u8.ToArray();
        var estate = await Estate.CreateDocumentAsync(bytes);
        await using (estate)
        {
            await using (var cold = await estate.Reader.OpenAsync(estate.Request, default))
            {
                _ = await ReadAsync(cold.Content);
            }
            await using (var db = await estate.Database.CreateContextAsync())
            {
                (await db.Set<DocumentVersionEntity>().SingleAsync()).IsLogicallyRemoved = true;
                await db.SaveChangesAsync();
            }
            estate.Box.Unavailable = true;

            await Assert.ThrowsAsync<FileNotFoundException>(
                () => estate.Reader.OpenAsync(estate.Request, default));

            Assert.Equal(1, estate.Box.Downloads);
        }
    }

    [Fact]
    public async Task FailedVersionWithRemoteIdsIsRejectedBeforeContentRead()
    {
        var estate = await Estate.CreateDocumentAsync("failed document version"u8.ToArray());
        await using (estate)
        {
            await using (var db = await estate.Database.CreateContextAsync())
            {
                (await db.Set<DocumentVersionEntity>().SingleAsync()).CustodyStatus =
                    DocumentCustodyStatus.Failed;
                await db.SaveChangesAsync();
            }

            await Assert.ThrowsAsync<FileNotFoundException>(
                () => estate.Reader.OpenAsync(estate.Request, default));

            Assert.Equal(0, estate.Box.Downloads);
        }
    }

    /// <summary>
    /// A warm read is the source with its cache entry: one SQL round trip,
    /// and a second only when the entry's expiry is due to be pushed out,
    /// which happens at most once an hour.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWarmReadCostsOneSqlRoundTripAndTwoWhenItExtendsTheEntry(bool document)
    {
        var bytes = "counted warm read"u8.ToArray();
        var estate = document ? await Estate.CreateDocumentAsync(bytes) : await Estate.CreateAsync(bytes);
        await using (estate)
        {
            await using (var cold = await estate.Reader.OpenAsync(estate.Request, default))
            {
                _ = await ReadAsync(cold.Content);
            }
            var commands = new SqlStatementCounter();
            var counted = new CachedDocumentContentStore(
                new PooledDbContextFactory<PegasusDbContext>(
                    new DbContextOptionsBuilder<PegasusDbContext>()
                        .UseSqlServer(estate.Database.ConnectionString)
                        .AddInterceptors(commands)
                        .Options),
                new CacheContainer(estate.Blob),
                new BoxContentClient(BoxOptions(), new HttpClient(estate.Box), new Header(), estate.Clock, TimeProviderMemoryCache.Create(estate.Clock)),
                estate.Clock);
            estate.Box.Unavailable = true;

            await using (var warm = await counted.OpenAsync(estate.Request, default))
            {
                Assert.Equal(bytes, await ReadAsync(warm.Content));
            }
            Assert.Equal(1, commands.Count);

            estate.Clock.Advance(TimeSpan.FromHours(2));
            commands.Reset();
            await using (var extended = await counted.OpenAsync(estate.Request, default))
            {
                Assert.Equal(bytes, await ReadAsync(extended.Content));
            }
            Assert.True(commands.Count <= 2, commands.Describe());
            Assert.Equal(1, estate.Box.Downloads);
            await using var db = await estate.Database.CreateContextAsync();
            Assert.Equal(
                estate.Clock.GetUtcNow().AddDays(14),
                (await db.Set<DocumentContentCacheEntryEntity>().SingleAsync()).ExpiresAtUtc);
        }
    }

    /// <summary>
    /// The race the read lease used to guard: a hit pushes the expiry out
    /// before it reads the object, and cleanup claims only expired entries, so
    /// a cleanup pass after the hit leaves the entry and its object alone.
    /// </summary>
    [Fact]
    public async Task AHitExtendsTheEntryBeforeReadingSoCleanupCannotRemoveItUnderTheRead()
    {
        var bytes = "touch before cleanup"u8.ToArray();
        var estate = await Estate.CreateAsync(bytes);
        await using (estate)
        {
            await using (var cold = await estate.Reader.OpenAsync(estate.Request, default))
            {
                _ = await ReadAsync(cold.Content);
            }
            await using (var db = await estate.Database.CreateContextAsync())
            {
                (await db.Set<DocumentContentCacheEntryEntity>().SingleAsync()).ExpiresAtUtc =
                    estate.Clock.GetUtcNow().AddMinutes(1);
                await db.SaveChangesAsync();
            }
            estate.Box.Unavailable = true;

            await using (var warm = await estate.Reader.OpenAsync(estate.Request, default))
            {
                Assert.Equal(bytes, await ReadAsync(warm.Content));
            }
            estate.Clock.Advance(TimeSpan.FromMinutes(2));
            var cleanup = await estate.Reader.ExecuteAsync(10, default);

            Assert.Equal(0, cleanup.Candidates);
            Assert.Equal(0, estate.Blob.DeleteCount);
            await using var verify = await estate.Database.CreateContextAsync();
            Assert.Single(await verify.Set<DocumentContentCacheEntryEntity>().ToArrayAsync());
        }
    }

    /// <summary>
    /// An entry past its expiry is never served, even before cleanup has come
    /// for it: the read goes to Box and records the entry afresh.
    /// </summary>
    [Fact]
    public async Task AnExpiredEntryIsReadFromBoxAgainEvenBeforeCleanupRuns()
    {
        var bytes = "expired before cleanup"u8.ToArray();
        var estate = await Estate.CreateAsync(bytes);
        await using (estate)
        {
            await using (var cold = await estate.Reader.OpenAsync(estate.Request, default))
            {
                _ = await ReadAsync(cold.Content);
            }
            await using (var db = await estate.Database.CreateContextAsync())
            {
                (await db.Set<DocumentContentCacheEntryEntity>().SingleAsync()).ExpiresAtUtc =
                    estate.Clock.GetUtcNow().AddMinutes(-1);
                await db.SaveChangesAsync();
            }

            await using (var reread = await estate.Reader.OpenAsync(estate.Request, default))
            {
                Assert.Equal(bytes, await ReadAsync(reread.Content));
            }

            Assert.Equal(2, estate.Box.Downloads);
            await using var verify = await estate.Database.CreateContextAsync();
            Assert.Equal(
                estate.Clock.GetUtcNow().AddDays(14),
                (await verify.Set<DocumentContentCacheEntryEntity>().SingleAsync()).ExpiresAtUtc);
        }
    }

    /// <summary>
    /// The export and the report read a Case's photographs cache first, one
    /// photograph per read: a cold one is read from Box once and cached, and
    /// the same one again is served from the cache without asking Box.
    /// </summary>
    [Fact]
    public async Task AManagedReadIsServedFromTheCacheAfterItsFirstRead()
    {
        var bytes = "cached photograph"u8.ToArray();
        var estate = await Estate.CreateDocumentAsync(bytes);
        await using (estate)
        {
            var request = estate.Request;
            var read = new ManagedDocumentContentRead(
                new ManagedDocumentContentAddress(
                    request.CaseId!.Value,
                    "QDOS091",
                    "holding",
                    Guid.NewGuid(),
                    1,
                    request.DocumentId!.Value,
                    request.VersionId!.Value,
                    1,
                    "source.bin",
                    "application/octet-stream",
                    "box-file-1",
                    "box-version-1"),
                request.ExpectedSha256,
                request.ExpectedContentLength);

            var cold = await estate.Reader.ReadVersionAsync(read, default);
            Assert.Equal(bytes, cold.ToArray());
            Assert.Equal(1, estate.Box.Downloads);

            estate.Box.Unavailable = true;
            var warm = await estate.Reader.ReadVersionAsync(read, default);
            Assert.Equal(bytes, warm.ToArray());
            Assert.Equal(1, estate.Box.Downloads);

            // A cached copy that fails verification is a miss, not a failed
            // export: that version is read from Box instead.
            estate.Box.Unavailable = false;
            estate.Blob.Content = "corrupt"u8.ToArray();
            var recovered = await estate.Reader.ReadVersionAsync(read, default);
            Assert.Equal(bytes, recovered.ToArray());
            Assert.Equal(2, estate.Box.Downloads);
        }
    }

    /// <summary>
    /// Box dropped the version's content but holds the file: both cached reads
    /// name the version by its place in the Box file, which an earlier
    /// regeneration, a document of its own, counts towards. A file that is
    /// itself gone keeps its ordinary answer.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AVersionBoxNoLongerHoldsIsNamedByItsPlaceInTheFile(bool managedRead, bool fileGone)
    {
        var bytes = "a dropped generation"u8.ToArray();
        var estate = await Estate.CreateDocumentAsync(bytes);
        await using (estate)
        {
            var request = estate.Request;
            await using (var db = await estate.Database.CreateContextAsync())
            {
                var filed = await db.Set<DocumentVersionEntity>().SingleAsync();
                var earlier = new CaseDocumentEntity
                {
                    Id = Guid.NewGuid(), CaseId = request.CaseId!.Value, Ordinal = 2,
                    SourceOccurrenceIdentity = "document-cache-earlier"
                };
                db.Add(earlier);
                db.Add(new DocumentVersionEntity
                {
                    Id = Guid.NewGuid(), DocumentId = earlier.Id, Version = 1, FileName = filed.FileName,
                    MediaType = filed.MediaType, ContentLength = filed.ContentLength, Sha256 = filed.Sha256,
                    BoxFileId = filed.BoxFileId, BoxVersionId = "box-version-0",
                    CustodyStatus = DocumentCustodyStatus.Confirmed,
                    CreatedAtUtc = filed.CreatedAtUtc.AddDays(-1),
                    CreatedBy = "test", IsCurrent = true
                });
                await db.SaveChangesAsync();
            }
            estate.Box.ContentMissing = true;
            estate.Box.FileMissing = fileGone;
            var managed = new ManagedDocumentContentRead(
                new ManagedDocumentContentAddress(
                    request.CaseId!.Value, "QDOS091", "holding", Guid.NewGuid(), 1,
                    request.DocumentId!.Value, request.VersionId!.Value, 1, "source.bin",
                    "application/octet-stream", "box-file-1", "box-version-1"),
                request.ExpectedSha256,
                request.ExpectedContentLength);

            var failure = await Assert.ThrowsAnyAsync<Exception>(async () =>
            {
                if (managedRead)
                {
                    _ = await estate.Reader.ReadVersionAsync(managed, default);
                }
                else
                {
                    await using var content = await estate.Reader.OpenAsync(request, default);
                }
            });

            if (fileGone)
            {
                Assert.IsNotType<RetainedVersionUnavailableException>(failure);
                return;
            }
            var refused = Assert.IsType<RetainedVersionUnavailableException>(failure);
            Assert.Equal(2, refused.Version);
            Assert.Equal(
                "This generation can no longer be opened: Box no longer holds version 2 of this file.",
                refused.Message);
        }
    }

    /// <summary>
    /// Whichever host files a document to Box publishes the copy while it holds
    /// the bytes, under the identity the read will ask for, so the first read
    /// of it is a hit and asks Box for nothing.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFiledFilesFirstReadIsACacheHitWithNoBoxCall(bool document)
    {
        var bytes = "filed and never opened"u8.ToArray();
        var estate = document ? await Estate.CreateDocumentAsync(bytes) : await Estate.CreateAsync(bytes);
        await using (estate)
        {
            estate.Box.Unavailable = true;
            var publisher = estate.Reader;

            await publisher.PublishAsync(
                KeyOf(estate.Request), bytes, estate.Request.ExpectedSha256, CancellationToken.None);

            Assert.Equal(1, estate.Blob.UploadCount);
            await using (var db = await estate.Database.CreateContextAsync())
            {
                var entry = await db.Set<DocumentContentCacheEntryEntity>().SingleAsync();
                Assert.Equal(estate.Request.VersionId, entry.DocumentVersionId);
                Assert.Equal(estate.Request.IntakeAssetId, entry.IntakeAssetId);
                Assert.Equal(CachedDocumentContentStore.OriginalVariant, entry.Variant);
                Assert.Equal(estate.Request.ExpectedSha256, entry.VerifiedSha256);
                Assert.Equal(bytes.LongLength, entry.VerifiedSize);
            }

            await using var read = await estate.Reader.OpenAsync(estate.Request, CancellationToken.None);
            Assert.Equal(bytes, await ReadAsync(read.Content));
            Assert.Equal(0, estate.Box.Downloads);
        }
    }

    /// <summary>
    /// A publish that fails is logged and forgotten: it never throws, so it
    /// cannot fail the filing it follows, and the next read misses and
    /// publishes as it always did.
    /// </summary>
    [Fact]
    public async Task AFailedPublishNeverThrowsAndTheNextReadPublishesAsItAlwaysDid()
    {
        var bytes = "publish that fails"u8.ToArray();
        var logger = new RecordingLogger();
        var estate = await Estate.CreateDocumentAsync(bytes, logger: logger);
        await using (estate)
        {
            var publisher = estate.Reader;
            estate.Blob.FailUploads = true;

            await publisher.PublishAsync(
                KeyOf(estate.Request), bytes, estate.Request.ExpectedSha256, CancellationToken.None);

            Assert.Equal([LogLevel.Warning], logger.Levels);
            Assert.Null(estate.Blob.Content);
            await using (var db = await estate.Database.CreateContextAsync())
            {
                Assert.Empty(await db.Set<DocumentContentCacheEntryEntity>().ToArrayAsync());
            }

            estate.Blob.FailUploads = false;
            await using var read = await estate.Reader.OpenAsync(estate.Request, CancellationToken.None);
            Assert.Equal(bytes, await ReadAsync(read.Content));
            Assert.Equal(1, estate.Box.Downloads);
            await using var verify = await estate.Database.CreateContextAsync();
            Assert.Single(await verify.Set<DocumentContentCacheEntryEntity>().ToArrayAsync());
        }
    }

    /// <summary>
    /// Filing is on the intake path, so a publish gives up after five seconds.
    /// </summary>
    [Fact]
    public void AFilingPublishGivesUpAfterFiveSeconds() =>
        Assert.Equal(TimeSpan.FromSeconds(5), CachedDocumentContentStore.FilingPublishTimeout);

    /// <summary>
    /// A store that hangs, or fails, on the first publish of a work item costs
    /// that work item that one wait: the rest of its publishes are skipped, even
    /// once the store answers again, and left to their first read. The next work
    /// item has a publisher of its own and publishes.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AfterOnePublishFailsOrTimesOutTheRestOfTheWorkItemsPublishesAreSkipped(bool hang)
    {
        var bytes = "one of a work item's files"u8.ToArray();
        var logger = new RecordingLogger();
        var estate = await Estate.CreateDocumentAsync(bytes, logger: logger);
        await using (estate)
        {
            var workItem = await estate.PublisherAsync(logger, TimeSpan.FromMilliseconds(300));
            var key = KeyOf(estate.Request);
            var hash = estate.Request.ExpectedSha256;
            estate.Blob.FailUploads = !hang;
            estate.Blob.HangUploads = hang;

            // A hung upload that never answers must not hold the filing: without the
            // bound this would never return, and the guard fails it instead of the run.
            await workItem.PublishAsync(key, bytes, hash, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal([LogLevel.Warning], logger.Levels);
            Assert.Equal(1, estate.Blob.UploadAttempts);

            estate.Blob.FailUploads = false;
            estate.Blob.HangUploads = false;
            await workItem.PublishAsync(key, bytes, hash, CancellationToken.None);

            Assert.Equal(1, estate.Blob.UploadAttempts);
            Assert.Equal([LogLevel.Warning], logger.Levels);
            Assert.Null(estate.Blob.Content);
            await using (var db = await estate.Database.CreateContextAsync())
            {
                Assert.Empty(await db.Set<DocumentContentCacheEntryEntity>().ToArrayAsync());
            }

            // A healthy publish writes to SQL as well, so it keeps the production bound.
            var nextWorkItem = await estate.PublisherAsync(logger);
            await nextWorkItem.PublishAsync(key, bytes, hash, CancellationToken.None);

            Assert.Equal(2, estate.Blob.UploadAttempts);
            Assert.Equal(1, estate.Blob.UploadCount);
            await using var verify = await estate.Database.CreateContextAsync();
            Assert.Single(await verify.Set<DocumentContentCacheEntryEntity>().ToArrayAsync());
        }
    }

    /// <summary>
    /// A work item files three files at a time. When the store hangs, its first
    /// wave gives up together after one bound and the rest never reach the
    /// store, so the work item waits once and not once for each wave.
    /// </summary>
    [Fact]
    public async Task AHungStoreHoldsAWorkItemForOneWaveOfThreeAndNotForEachWave()
    {
        var bytes = "seven files of one work item"u8.ToArray();
        var logger = new RecordingLogger();
        var estate = await Estate.CreateDocumentAsync(bytes, logger: logger);
        await using (estate)
        {
            var workItem = await estate.PublisherAsync(logger, TimeSpan.FromMilliseconds(300));
            var key = KeyOf(estate.Request);
            var hash = estate.Request.ExpectedSha256;
            estate.Blob.HangUploads = true;

            await Parallel.ForEachAsync(
                    Enumerable.Range(0, 7),
                    new ParallelOptions { MaxDegreeOfParallelism = 3 },
                    async (_, token) => await workItem.PublishAsync(key, bytes, hash, token))
                .WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(3, estate.Blob.UploadAttempts);
            Assert.Equal([LogLevel.Warning, LogLevel.Warning, LogLevel.Warning], logger.Levels);
        }
    }

    /// <summary>
    /// The publisher checks the bytes it is given against the hash and length
    /// it was given, so a caller's mistake never becomes a cache copy that a
    /// later read would refuse.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BytesThatDoNotMatchTheirHashOrLengthAreNotPublished(bool wrongLength)
    {
        var bytes = "bytes the caller filed"u8.ToArray();
        var logger = new RecordingLogger();
        var estate = await Estate.CreateDocumentAsync(bytes, logger: logger);
        await using (estate)
        {
            var publisher = estate.Reader;
            var request = estate.Request;

            if (wrongLength)
            {
                await using var stream = new MemoryStream(bytes, writable: false);
                await publisher.PublishAsync(
                    KeyOf(request), stream, request.ExpectedSha256, bytes.Length + 1, CancellationToken.None);
            }
            else
            {
                await publisher.PublishAsync(
                    KeyOf(request), "different bytes here"u8.ToArray(), request.ExpectedSha256, CancellationToken.None);
            }

            Assert.Equal([LogLevel.Warning], logger.Levels);
            Assert.Equal(0, estate.Blob.UploadCount);
            await using var db = await estate.Database.CreateContextAsync();
            Assert.Empty(await db.Set<DocumentContentCacheEntryEntity>().ToArrayAsync());
        }
    }

    /// <summary>
    /// Filings of one work item run three at a time, so the publisher holds no
    /// state between calls: each publish uses its own context and one entry
    /// results per version.
    /// </summary>
    [Fact]
    public async Task PublishesOfDifferentVersionsMayRunAtTheSameTime()
    {
        var estate = await Estate.CreateDocumentAsync("one of three"u8.ToArray());
        await using (estate)
        {
            var container = new NamedCacheContainer();
            await using var scope = estate.Database.CreateAsyncScope();
            var publisher = new CachedDocumentContentStore(
                scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
                container,
                new BoxContentClient(BoxOptions(), new HttpClient(estate.Box), new Header(), estate.Clock, TimeProviderMemoryCache.Create(estate.Clock)),
                estate.Clock);
            var versions = new List<(Guid VersionId, byte[] Bytes)>();
            await using (var db = await estate.Database.CreateContextAsync())
            {
                var document = await db.Set<CaseDocumentEntity>().SingleAsync();
                for (var index = 0; index < 3; index++)
                {
                    var bytes = Encoding.UTF8.GetBytes($"concurrent filed version {index}");
                    var version = new DocumentVersionEntity
                    {
                        Id = Guid.NewGuid(), DocumentId = document.Id, Version = 10 + index,
                        FileName = $"filed-{index}.bin", MediaType = "application/octet-stream",
                        ContentLength = bytes.Length, Sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
                        BoxFileId = $"box-file-{index}", BoxVersionId = $"box-version-{index}",
                        CustodyStatus = DocumentCustodyStatus.Confirmed, CreatedAtUtc = DateTimeOffset.UtcNow,
                        CreatedBy = "test"
                    };
                    db.Add(version);
                    versions.Add((version.Id, bytes));
                }
                await db.SaveChangesAsync();
            }

            await Task.WhenAll(versions.Select(item => publisher.PublishAsync(
                DocumentContentCacheKey.ForVersion(item.VersionId),
                item.Bytes,
                Convert.ToHexString(SHA256.HashData(item.Bytes)).ToLowerInvariant(),
                CancellationToken.None)));

            await using var verify = await estate.Database.CreateContextAsync();
            var entries = await verify.Set<DocumentContentCacheEntryEntity>().ToArrayAsync();
            Assert.Equal(
                versions.Select(item => item.VersionId).Order(),
                entries.Select(entry => entry.DocumentVersionId!.Value).Order());
            Assert.Equal(3, container.UploadCount);
        }
    }

    /// <summary>
    /// A completion that filed a file without holding its bytes has the
    /// publisher read the copy intake retained. That copy is Azure storage:
    /// Box is asked for nothing, and the first read is a hit.
    /// </summary>
    [Fact]
    public async Task ARetainedIntakeCopyIsPublishedFromTheRetainedCopyAndNotFromBox()
    {
        var bytes = "photograph retained by intake"u8.ToArray();
        var estate = await Estate.CreateDocumentAsync(bytes);
        await using (estate)
        {
            estate.Box.Unavailable = true;
            var publisher = await estate.RetainedCopyPublisherAsync(
                new RetainedCopies(new() { ["retained/photo"] = bytes }));

            await publisher.PublishRetainedIntakeCopyAsync(
                DocumentContentCacheKey.ForVersion(estate.Request.VersionId!.Value),
                "retained/photo",
                estate.Request.ExpectedSha256,
                bytes.LongLength,
                CancellationToken.None);

            Assert.Equal(1, estate.Blob.UploadCount);
            await using var read = await estate.Reader.OpenAsync(estate.Request, CancellationToken.None);
            Assert.Equal(bytes, await ReadAsync(read.Content));
            Assert.Equal(0, estate.Box.Downloads);
        }
    }

    /// <summary>
    /// A retained copy that is missing, or that no longer holds the bytes that
    /// were filed, publishes nothing and fails nothing.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARetainedCopyThatIsMissingOrDiffersIsNotPublished(bool differs)
    {
        var bytes = "photograph filed to Box"u8.ToArray();
        var logger = new RecordingLogger();
        var estate = await Estate.CreateDocumentAsync(bytes, logger: logger);
        await using (estate)
        {
            var copies = new Dictionary<string, byte[]>();
            if (differs)
            {
                copies["retained/photo"] = "another photograph"u8.ToArray();
            }
            var publisher = await estate.RetainedCopyPublisherAsync(new RetainedCopies(copies), logger);

            await publisher.PublishRetainedIntakeCopyAsync(
                DocumentContentCacheKey.ForVersion(estate.Request.VersionId!.Value),
                "retained/photo",
                estate.Request.ExpectedSha256,
                bytes.LongLength,
                CancellationToken.None);

            Assert.Equal([LogLevel.Warning], logger.Levels);
            Assert.Equal(0, estate.Blob.UploadCount);
            await using var db = await estate.Database.CreateContextAsync();
            Assert.Empty(await db.Set<DocumentContentCacheEntryEntity>().ToArrayAsync());
        }
    }

    /// <summary>
    /// An original is kept fourteen days after it was filed or last read. A read
    /// pushes the expiry out, at most once an hour; cleanup claims nothing until
    /// the fortnight has passed and then removes the entry and its object.
    /// </summary>
    [Fact]
    public async Task AnOriginalIsKeptFourteenDaysAfterItsLastReadAndCleanupThenRemovesIt()
    {
        var bytes = "kept for a fortnight"u8.ToArray();
        var estate = await Estate.CreateAsync(bytes);
        await using (estate)
        {
            estate.Box.Unavailable = true;
            var filedAt = estate.Clock.GetUtcNow();
            await estate.Reader.PublishAsync(
                KeyOf(estate.Request), bytes, estate.Request.ExpectedSha256, CancellationToken.None);
            Assert.Equal(filedAt.AddDays(14), await ExpiryAsync(estate));

            // Thirteen days on it is still a hit, and the read pushes the expiry
            // out to a fortnight from now.
            estate.Clock.Advance(TimeSpan.FromDays(13));
            await using (var read = await estate.Reader.OpenAsync(estate.Request, CancellationToken.None))
            {
                Assert.Equal(bytes, await ReadAsync(read.Content));
            }
            var lastRead = estate.Clock.GetUtcNow();
            Assert.Equal(lastRead.AddDays(14), await ExpiryAsync(estate));

            // A hit inside the hour writes nothing.
            estate.Clock.Advance(TimeSpan.FromMinutes(30));
            await using (var again = await estate.Reader.OpenAsync(estate.Request, CancellationToken.None))
            {
                Assert.Equal(bytes, await ReadAsync(again.Content));
            }
            Assert.Equal(lastRead.AddDays(14), await ExpiryAsync(estate));

            // Cleanup claims nothing while the entry is live.
            estate.Clock.Advance(TimeSpan.FromDays(13));
            Assert.Equal(0, (await estate.Reader.ExecuteAsync(10, CancellationToken.None)).Candidates);
            Assert.Equal(0, estate.Blob.DeleteCount);

            // Fourteen days after its last read it is expired, and cleanup removes it.
            estate.Clock.Advance(TimeSpan.FromDays(1).Add(TimeSpan.FromMinutes(1)));
            var cleanup = await estate.Reader.ExecuteAsync(10, CancellationToken.None);
            Assert.Equal(1, cleanup.Candidates);
            Assert.Equal(1, cleanup.Deleted);
            Assert.Null(estate.Blob.Content);
            await using var db = await estate.Database.CreateContextAsync();
            Assert.Empty(await db.Set<DocumentContentCacheEntryEntity>().ToArrayAsync());
            Assert.Equal(0, estate.Box.Downloads);
        }
    }

    /// <summary>
    /// One pass claims, deletes and removes a batch of expired entries in a
    /// fixed number of SQL commands whatever its size: the select, one claim,
    /// one read of what was claimed and one delete. Nothing expired costs the
    /// select alone and calls no object.
    /// </summary>
    [Fact]
    public async Task CleanupRemovesAWholeBatchOfExpiredEntries()
    {
        var estate = await Estate.CreateDocumentAsync("first pinned image"u8.ToArray());
        await using (estate)
        {
            var commands = new SqlStatementCounter();
            var cache = await ExpiredCacheAsync(estate, 9, commands);

            var result = await cache.Store.ExecuteAsync(50, CancellationToken.None);

            Assert.Equal(new DocumentContentCacheCleanupResult(9, 9, 0, 0), result);
            Assert.True(commands.Count <= 4, commands.Describe());
            Assert.Equal(9, cache.Container.Blobs.Count);
            Assert.All(cache.Container.Blobs, blob => Assert.Equal(1, blob.DeleteCount));
            Assert.Empty(await EntriesAsync(estate));

            commands.Reset();
            var idle = await cache.Store.ExecuteAsync(50, CancellationToken.None);

            Assert.Equal(new DocumentContentCacheCleanupResult(0, 0, 0, 0), idle);
            Assert.Equal(1, commands.Count);
            Assert.All(cache.Container.Blobs, blob => Assert.Equal(1, blob.DeleteCount));
        }
    }

    /// <summary>
    /// The claimed objects are deleted four at a time: with nine claimed, four
    /// deletes are in flight and a fifth does not start until one finishes.
    /// </summary>
    [Fact]
    public async Task CleanupDeletesBlobsInParallelButNeverMoreThanTheBound()
    {
        var estate = await Estate.CreateDocumentAsync("first pinned image"u8.ToArray());
        await using (estate)
        {
            var cache = await ExpiredCacheAsync(estate, 9);
            var gate = new Lock();
            var started = 0;
            var inFlight = 0;
            var peak = 0;
            var fourInFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            foreach (var blob in cache.Container.Blobs)
            {
                blob.OnDelete = async () =>
                {
                    lock (gate)
                    {
                        started++;
                        inFlight++;
                        peak = Math.Max(peak, inFlight);
                        if (inFlight == 4) fourInFlight.TrySetResult();
                    }
                    await release.Task;
                    lock (gate) { inFlight--; }
                };
            }

            var pass = cache.Store.ExecuteAsync(50, CancellationToken.None);
            try
            {
                await fourInFlight.Task.WaitAsync(TimeSpan.FromSeconds(30));
                await Task.Delay(TimeSpan.FromMilliseconds(250));
                lock (gate) { Assert.Equal(4, started); }
            }
            finally
            {
                release.TrySetResult();
            }
            var result = await pass;

            Assert.Equal(new DocumentContentCacheCleanupResult(9, 9, 0, 0), result);
            lock (gate)
            {
                Assert.Equal(9, started);
                Assert.Equal(4, peak);
            }
        }
    }

    /// <summary>
    /// A row a publisher changed after the pass read it is never deleted: one
    /// changed before the claim is not claimed and its object is not touched,
    /// and one changed while its object is deleted keeps its row because the
    /// delete is guarded by the pass's token.
    /// </summary>
    [Fact]
    public async Task ARowWhoseTokenChangesDuringTheBatchIsSkippedNotDeleted()
    {
        var estate = await Estate.CreateDocumentAsync("first pinned image"u8.ToArray());
        await using (estate)
        {
            var beforeClaim = new BeforeFirstUpdateInterceptor();
            var cache = await ExpiredCacheAsync(estate, 9, beforeClaim);
            var changedBeforeClaim = cache.Images[0].Request.VersionId!.Value;
            var changedDuringDelete = cache.Images[1].Request.VersionId!.Value;
            var firstToken = Guid.NewGuid();
            var secondToken = Guid.NewGuid();
            beforeClaim.Arm(() => ChangeTokenAsync(estate, changedBeforeClaim, firstToken));
            cache.Container.BlobOf(changedDuringDelete).OnDelete =
                () => ChangeTokenAsync(estate, changedDuringDelete, secondToken);

            var result = await cache.Store.ExecuteAsync(50, CancellationToken.None);

            Assert.Equal(new DocumentContentCacheCleanupResult(9, 7, 2, 0), result);
            Assert.Equal(0, cache.Container.BlobOf(changedBeforeClaim).DeleteCount);
            Assert.Equal(1, cache.Container.BlobOf(changedDuringDelete).DeleteCount);
            var surviving = (await EntriesAsync(estate)).ToDictionary(entry => entry.DocumentVersionId!.Value);
            Assert.Equal(2, surviving.Count);
            Assert.Equal(firstToken, surviving[changedBeforeClaim].ConcurrencyToken);
            Assert.Equal(secondToken, surviving[changedDuringDelete].ConcurrencyToken);
        }
    }

    /// <summary>
    /// An object's own failure is handled on its own row and does not hold
    /// back the rest of the batch: an object already gone is removed with its
    /// row, a replaced object (412) and any other failure release their row
    /// with the outcome recorded.
    /// </summary>
    [Fact]
    public async Task PerRowBlobFailuresAreHandledOnTheirOwnRowsWhileTheRestOfTheBatchIsRemoved()
    {
        var estate = await Estate.CreateDocumentAsync("first pinned image"u8.ToArray());
        await using (estate)
        {
            var cache = await ExpiredCacheAsync(estate, 4);
            var versions = cache.Images.Select(image => image.Request.VersionId!.Value).ToArray();
            var (deleted, missing, replaced, failing) = (versions[0], versions[1], versions[2], versions[3]);
            cache.Container.BlobOf(missing).DeleteFailureStatus = 404;
            var replacedBlob = cache.Container.BlobOf(replaced);
            replacedBlob.ReplaceContent(replacedBlob.Content!);
            cache.Container.BlobOf(failing).DeleteFailureStatus = 500;
            var before = (await EntriesAsync(estate)).ToDictionary(entry => entry.DocumentVersionId!.Value);

            var result = await cache.Store.ExecuteAsync(50, CancellationToken.None);

            Assert.Equal(new DocumentContentCacheCleanupResult(4, 2, 0, 2), result);
            var remaining = (await EntriesAsync(estate)).ToDictionary(entry => entry.DocumentVersionId!.Value);
            Assert.Equal(new[] { replaced, failing }.Order(), remaining.Keys.Order());
            Assert.Null(remaining[replaced].ReadLeaseExpiresAtUtc);
            Assert.NotEqual(before[replaced].ConcurrencyToken, remaining[replaced].ConcurrencyToken);
            Assert.Equal("RequestFailedException:412", remaining[replaced].LastCleanupOutcome);
            Assert.Equal("\"2\"", remaining[replaced].ETag);
            Assert.Null(remaining[failing].ReadLeaseExpiresAtUtc);
            Assert.NotEqual(before[failing].ConcurrencyToken, remaining[failing].ConcurrencyToken);
            Assert.Equal("RequestFailedException:500", remaining[failing].LastCleanupOutcome);
            Assert.Equal(1, cache.Container.BlobOf(deleted).DeleteCount);
        }
    }

    /// <summary>
    /// A store answers a guarded delete of an object it does not hold with 412
    /// too. The row goes in that same pass: rows are taken oldest first, so a
    /// batch of them left in place would be every later pass's whole batch.
    /// </summary>
    [Fact]
    public async Task ARowWhoseObjectIsMissingBehindAFailedPreconditionIsRemovedInThatPass()
    {
        var estate = await Estate.CreateDocumentAsync("first pinned image"u8.ToArray());
        await using (estate)
        {
            var cache = await ExpiredCacheAsync(estate, 3);
            var missing = cache.Images[0].Request.VersionId!.Value;
            var blob = cache.Container.BlobOf(missing);
            blob.Content = null;
            blob.MissingContentIsNotFound = true;
            blob.DeletePreconditionFails = true;

            var result = await cache.Store.ExecuteAsync(50, CancellationToken.None);

            Assert.Equal(new DocumentContentCacheCleanupResult(3, 3, 0, 0), result);
            Assert.Empty(await EntriesAsync(estate));
        }
    }

    /// <summary>
    /// A publisher that finds the pass's lease lapsed records its access by
    /// moving the expiry and keeps the token, so the delete reads the expiry too.
    /// </summary>
    [Fact]
    public async Task ARowRenewedUnderTheSameTokenDuringTheBatchIsRetained()
    {
        var estate = await Estate.CreateDocumentAsync("first pinned image"u8.ToArray());
        await using (estate)
        {
            var cache = await ExpiredCacheAsync(estate, 3);
            var renewed = cache.Images[0].Request.VersionId!.Value;
            cache.Container.BlobOf(renewed).OnDelete = async () =>
            {
                await using var db = await estate.Database.CreateContextAsync();
                await db.Set<DocumentContentCacheEntryEntity>()
                    .Where(entry => entry.DocumentVersionId == renewed)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(
                        entry => entry.ExpiresAtUtc, estate.Clock.GetUtcNow().AddDays(14)));
            };

            var result = await cache.Store.ExecuteAsync(50, CancellationToken.None);

            Assert.Equal(new DocumentContentCacheCleanupResult(3, 2, 1, 0), result);
            Assert.Equal(renewed, Assert.Single(await EntriesAsync(estate)).DocumentVersionId);
        }
    }

    private sealed record ExpiredCache(
        List<(ReadLogicalDocumentVersionRequest Request, byte[] Bytes)> Images,
        NamedCacheContainer Container,
        CachedDocumentContentStore Store);

    /// <summary>
    /// The estate's Case with <paramref name="count"/> filed versions, each
    /// cached under an object of its own and now past its expiry, and a store
    /// over that cache whose SQL the given interceptors see.
    /// </summary>
    private static async Task<ExpiredCache> ExpiredCacheAsync(
        Estate estate, int count, params IInterceptor[] interceptors)
    {
        var images = await AddVersionsAsync(
            estate,
            Enumerable.Range(2, count - 1).Select(number => $"batch image {number}").ToArray());
        var container = new NamedCacheContainer();
        var box = new BoxContentClient(BoxOptions(), new HttpClient(estate.Box), new Header(), estate.Clock, TimeProviderMemoryCache.Create(estate.Clock));
        await using (var scope = estate.Database.CreateAsyncScope())
        {
            var filing = new CachedDocumentContentStore(
                scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
                container,
                box,
                estate.Clock);
            foreach (var image in images)
            {
                await filing.PublishAsync(
                    KeyOf(image.Request), image.Bytes, image.Request.ExpectedSha256, CancellationToken.None);
            }
        }
        estate.Clock.Advance(TimeSpan.FromDays(15));
        var store = new CachedDocumentContentStore(
            new PooledDbContextFactory<PegasusDbContext>(
                new DbContextOptionsBuilder<PegasusDbContext>()
                    .UseSqlServer(estate.Database.ConnectionString)
                    .AddInterceptors(interceptors)
                    .Options),
            container,
            box,
            estate.Clock);
        return new(images, container, store);
    }

    private static async Task<DocumentContentCacheEntryEntity[]> EntriesAsync(Estate estate)
    {
        await using var db = await estate.Database.CreateContextAsync();
        return await db.Set<DocumentContentCacheEntryEntity>().AsNoTracking().ToArrayAsync();
    }

    /// <summary>Changes a version's entry token through SQL, as a publisher that found its lease lapsed would.</summary>
    private static async Task ChangeTokenAsync(Estate estate, Guid versionId, Guid token)
    {
        await using var db = await estate.Database.CreateContextAsync();
        await db.Set<DocumentContentCacheEntryEntity>()
            .Where(value => value.DocumentVersionId == versionId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(value => value.ConcurrencyToken, token));
    }

    private static async Task<DateTimeOffset> ExpiryAsync(Estate estate)
    {
        await using var db = await estate.Database.CreateContextAsync();
        return (await db.Set<DocumentContentCacheEntryEntity>().AsNoTracking().SingleAsync()).ExpiresAtUtc;
    }

    /// <summary>
    /// A report's pinned images are looked up together: the authorised sources
    /// and the cache entries are two SQL calls whatever the number of images,
    /// and each cached image then opens with no more, until its expiry is due
    /// to be pushed out and it costs one update. Read one at a time, each image
    /// costs one call of its own.
    /// </summary>
    [Fact]
    public async Task ThreePinnedImagesAreLookedUpInTwoSqlCallsAndOpenFromTheCacheWithNoMore()
    {
        var estate = await Estate.CreateDocumentAsync("first pinned image"u8.ToArray());
        await using (estate)
        {
            var images = await AddVersionsAsync(estate, "second pinned image", "third pinned image");
            var container = new NamedCacheContainer();
            await using var scope = estate.Database.CreateAsyncScope();
            var box = new BoxContentClient(BoxOptions(), new HttpClient(estate.Box), new Header(), estate.Clock, TimeProviderMemoryCache.Create(estate.Clock));
            var filing = new CachedDocumentContentStore(
                scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
                container,
                box,
                estate.Clock);
            foreach (var image in images)
            {
                await filing.PublishAsync(
                    KeyOf(image.Request), image.Bytes, image.Request.ExpectedSha256, CancellationToken.None);
            }
            var commands = new SqlStatementCounter();
            var counted = new CachedDocumentContentStore(
                new PooledDbContextFactory<PegasusDbContext>(
                    new DbContextOptionsBuilder<PegasusDbContext>()
                        .UseSqlServer(estate.Database.ConnectionString)
                        .AddInterceptors(commands)
                        .Options),
                container,
                box,
                estate.Clock);
            estate.Box.Unavailable = true;
            var first = images[0].Request;
            LogicalDocumentVersionRead[] versions =
            [
                .. images.Select(image => new LogicalDocumentVersionRead(
                    image.Request.DocumentId!.Value,
                    image.Request.VersionId!.Value,
                    image.Request.ExpectedSha256,
                    image.Request.ExpectedContentLength))
            ];

            // Before: each image is a read of its own, at one call each.
            foreach (var image in images)
            {
                await using var single = await counted.OpenAsync(image.Request, CancellationToken.None);
                Assert.Equal(image.Bytes, await ReadAsync(single.Content));
            }
            Assert.True(commands.Count <= 3, commands.Describe());

            // After: two calls for all of them, and none as each one opens.
            commands.Reset();
            var prepared = await counted.PrepareAsync(
                first.Actor, first.CaseId!.Value, versions, CancellationToken.None);
            Assert.True(commands.Count <= 2, commands.Describe());
            for (var index = 0; index < images.Count; index++)
            {
                await using var content = await prepared[index].OpenAsync(CancellationToken.None);
                Assert.Equal(images[index].Bytes, await ReadAsync(content.Content));
                Assert.Equal(images[index].Request.VersionId, content.VersionId);
            }
            Assert.True(commands.Count <= 2, commands.Describe());
            Assert.Equal(0, estate.Box.Downloads);

            // Once an hour an entry's expiry is pushed out, and that is one update
            // as its image opens.
            estate.Clock.Advance(TimeSpan.FromHours(2));
            commands.Reset();
            prepared = await counted.PrepareAsync(
                first.Actor, first.CaseId!.Value, versions, CancellationToken.None);
            foreach (var handle in prepared)
            {
                await using var content = await handle.OpenAsync(CancellationToken.None);
                _ = await ReadAsync(content.Content);
            }
            Assert.True(commands.Count <= 2 + images.Count, commands.Describe());
            Assert.Equal(0, estate.Box.Downloads);
        }
    }

    /// <summary>
    /// Preparing many versions never fails one because of another: a version
    /// that cannot be served fails when its own handle is opened, as a single
    /// read of it would, and the others open.
    /// </summary>
    [Fact]
    public async Task APreparedVersionThatCannotBeServedFailsWhenItIsOpenedAndNotItsNeighbours()
    {
        var bytes = "an image that can be served"u8.ToArray();
        var estate = await Estate.CreateDocumentAsync(bytes);
        await using (estate)
        {
            var request = estate.Request;
            estate.Box.Unavailable = true;
            await estate.Reader.PublishAsync(
                KeyOf(request), bytes, request.ExpectedSha256, CancellationToken.None);
            LogicalDocumentVersionRead[] versions =
            [
                new(request.DocumentId!.Value, request.VersionId!.Value, request.ExpectedSha256, bytes.Length),
                new(request.DocumentId!.Value, Guid.NewGuid(), request.ExpectedSha256, bytes.Length),
                new(Guid.NewGuid(), request.VersionId!.Value, request.ExpectedSha256, bytes.Length)
            ];

            var prepared = await estate.Reader.PrepareAsync(
                request.Actor, request.CaseId!.Value, versions, CancellationToken.None);

            Assert.Equal(3, prepared.Count);
            await using (var served = await prepared[0].OpenAsync(CancellationToken.None))
            {
                Assert.Equal(bytes, await ReadAsync(served.Content));
            }
            await Assert.ThrowsAsync<FileNotFoundException>(
                () => prepared[1].OpenAsync(CancellationToken.None));
            await Assert.ThrowsAsync<FileNotFoundException>(
                () => prepared[2].OpenAsync(CancellationToken.None));
        }
    }

    /// <summary>
    /// A prepared handle reads a cached original into memory, and offers
    /// derived copies of its own version only: none where the version is not
    /// served under the identity asked for. A kept copy is read back under its
    /// own version and name, and lives unread as long as the cached original it
    /// is made from: still there a day and a minute later, gone once that
    /// lifetime has passed since it was last read. What is kept is loaded with
    /// the other lookups, so a copy that is not held costs no call.
    /// </summary>
    [Fact]
    public async Task APreparedHandleReadsACachedOriginalIntoMemoryAndKeepsCopiesForItsOwnVersion()
    {
        var estate = await Estate.CreateDocumentAsync("first pinned image"u8.ToArray());
        await using (estate)
        {
            var images = await AddVersionsAsync(estate, "second pinned image");
            await using var scope = estate.Database.CreateAsyncScope();
            var commands = new SqlStatementCounter();
            var store = new CachedDocumentContentStore(
                new PooledDbContextFactory<PegasusDbContext>(
                    new DbContextOptionsBuilder<PegasusDbContext>()
                        .UseSqlServer(estate.Database.ConnectionString)
                        .AddInterceptors(commands)
                        .Options),
                new NamedCacheContainer(),
                new BoxContentClient(BoxOptions(), new HttpClient(estate.Box), new Header(), estate.Clock, TimeProviderMemoryCache.Create(estate.Clock)),
                estate.Clock);
            foreach (var image in images)
            {
                await store.PublishAsync(
                    KeyOf(image.Request), image.Bytes, image.Request.ExpectedSha256, CancellationToken.None);
            }
            estate.Box.Unavailable = true;
            var first = images[0].Request;
            var second = images[1].Request;
            LogicalDocumentVersionRead[] versions =
            [
                new(first.DocumentId!.Value, first.VersionId!.Value, first.ExpectedSha256, first.ExpectedContentLength),
                new(second.DocumentId!.Value, second.VersionId!.Value, second.ExpectedSha256, second.ExpectedContentLength),
                new(first.DocumentId!.Value, first.VersionId!.Value, second.ExpectedSha256, first.ExpectedContentLength),
                new(first.DocumentId!.Value, Guid.NewGuid(), first.ExpectedSha256, first.ExpectedContentLength),
            ];

            var prepared = await store.PrepareAsync(
                first.Actor, first.CaseId!.Value, versions, CancellationToken.None);

            await using (var content = await prepared[0].OpenAsync(CancellationToken.None))
            {
                Assert.IsType<MemoryStream>(content.Content);
                Assert.Equal(images[0].Bytes, await ReadAsync(content.Content));
            }
            Assert.Null(prepared[2].DerivedCopies);
            Assert.Null(prepared[3].DerivedCopies);
            var picture = "a print picture"u8.ToArray();
            commands.Reset();
            Assert.Null(await prepared[0].DerivedCopies!.ReadAsync("print-one", CancellationToken.None));
            Assert.Null(await prepared[1].DerivedCopies!.ReadAsync("print-one", CancellationToken.None));
            Assert.True(commands.Count == 0, commands.Describe());
            await prepared[0].DerivedCopies!.KeepAsync("print-one", picture, CancellationToken.None);

            commands.Reset();
            var again = await store.PrepareAsync(
                first.Actor, first.CaseId!.Value, versions, CancellationToken.None);
            Assert.Equal(picture, await again[0].DerivedCopies!.ReadAsync("print-one", CancellationToken.None));
            Assert.Null(await again[0].DerivedCopies!.ReadAsync("print-two", CancellationToken.None));
            Assert.Null(await again[1].DerivedCopies!.ReadAsync("print-one", CancellationToken.None));
            Assert.True(commands.Count <= 2, commands.Describe());
            // The same for versions the caller authorised itself (a preview):
            // one lookup for all of them.
            commands.Reset();
            var byVersion = store.DerivedCopiesOf(
                first.Actor, [first.VersionId!.Value, second.VersionId!.Value]);
            Assert.Equal(0, commands.Count);
            Assert.Equal(
                picture,
                await byVersion[first.VersionId!.Value].ReadAsync("print-one", CancellationToken.None));
            Assert.Null(await byVersion[second.VersionId!.Value].ReadAsync("print-one", CancellationToken.None));
            Assert.True(commands.Count <= 1, commands.Describe());
            await using (var db = await estate.Database.CreateContextAsync())
            {
                var entry = await db.Set<DocumentContentCacheEntryEntity>()
                    .SingleAsync(value => value.Variant == "print-one");
                Assert.Equal(first.VersionId, entry.DocumentVersionId);
                Assert.Equal(
                    estate.Clock.GetUtcNow().Add(CachedDocumentContentStore.IdleLifetime), entry.ExpiresAtUtc);
            }
            // The original is untouched by what is kept beside it.
            await using (var content = await prepared[0].OpenAsync(CancellationToken.None))
            {
                Assert.Equal(images[0].Bytes, await ReadAsync(content.Content));
            }
            Assert.Equal(0, estate.Box.Downloads);

            // A prepared thumbnail's day is not the print picture's lifetime.
            estate.Clock.Advance(TimeSpan.FromDays(1).Add(TimeSpan.FromMinutes(1)));
            Assert.Equal(
                picture,
                await store.DerivedCopiesOf(first.Actor, [first.VersionId!.Value])[first.VersionId!.Value]
                    .ReadAsync("print-one", CancellationToken.None));
            // That read pushed its expiry out by the original's lifetime, and
            // once the lifetime has passed unread it is gone.
            estate.Clock.Advance(CachedDocumentContentStore.IdleLifetime);
            Assert.Null(
                await store.DerivedCopiesOf(first.Actor, [first.VersionId!.Value])[first.VersionId!.Value]
                    .ReadAsync("print-one", CancellationToken.None));
        }
    }

    /// <summary>
    /// A report's print picture is kept in the same table under its own name;
    /// it is not the thumbnail of a saved rotation and crop, which is still
    /// listed for making.
    /// </summary>
    [Fact]
    public async Task AReportsPrintPictureIsNotTheSavedVariantsThumbnail()
    {
        var image = TransparentPng(width: 960, height: 480);
        var estate = await Estate.CreateDocumentAsync(image, "image/png");
        await using (estate)
        {
            var now = estate.Clock.GetUtcNow();
            var versionId = estate.Request.VersionId!.Value;
            await using (var db = await estate.Database.CreateContextAsync())
            {
                (await db.Set<DocumentVersionEntity>().SingleAsync()).CreatedAtUtc = now.AddHours(-1);
                db.Add(new DocumentOccurrenceEntity
                {
                    Id = Guid.NewGuid(), CaseId = estate.Request.CaseId!.Value,
                    DocumentId = estate.Request.DocumentId!.Value, VersionId = versionId,
                    Ordinal = 1, SourceOccurrenceIdentity = "printed", OperationKey = "printed",
                    SemanticRole = DocumentSemanticRole.Image, Source = DocumentSource.StaffUpload,
                    RecordedAtUtc = now.AddHours(-1), PreparedAtUtc = now.AddMinutes(-5),
                    RotationDegrees = 90
                });
                db.Add(new DocumentContentCacheEntryEntity
                {
                    Id = Guid.NewGuid(), DocumentVersionId = versionId,
                    Variant = ReportPhotoPreparation.KeptPrefix + "picture",
                    BlobIdentity = "print-picture", VerifiedSha256 = estate.Request.ExpectedSha256,
                    // Written now, it lives as long as a cached original, past
                    // a prepared thumbnail's day: still no thumbnail.
                    VerifiedSize = 64, ExpiresAtUtc = now.Add(CachedDocumentContentStore.IdleLifetime),
                    ConcurrencyToken = Guid.NewGuid()
                });
                await db.SaveChangesAsync();
            }
            await using var scope = estate.Database.CreateAsyncScope();
            var candidates = new EfDocumentThumbnailCandidates(
                scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
                estate.Clock);

            var listed = await candidates.ListAsync(5, CancellationToken.None);

            Assert.Equal(
                [CaseAssetRotation.None, CaseAssetRotation.Clockwise90],
                listed.Select(candidate => candidate.Rotation));
        }
    }

    [Fact]
    public async Task PrintPictureCandidatesKeepTheMissingOverviewSlotAndNoticeEdits()
    {
        var image = TransparentPng(width: 960, height: 480);
        var estate = await Estate.CreateDocumentAsync(image, "image/png");
        await using (estate)
        {
            var now = estate.Clock.GetUtcNow();
            var versionId = estate.Request.VersionId!.Value;
            var occurrenceId = Guid.NewGuid();
            await using (var db = await estate.Database.CreateContextAsync())
            {
                (await db.Set<DocumentVersionEntity>().SingleAsync()).CreatedAtUtc = now.AddHours(-1);
                db.Add(new DocumentOccurrenceEntity
                {
                    Id = occurrenceId, CaseId = estate.Request.CaseId!.Value,
                    DocumentId = estate.Request.DocumentId!.Value, VersionId = versionId,
                    Ordinal = 1, SourceOccurrenceIdentity = "print-sweep", OperationKey = "print-sweep",
                    SemanticRole = DocumentSemanticRole.Image, Source = DocumentSource.StaffUpload,
                    RecordedAtUtc = now.AddHours(-1), PreparedAtUtc = now.AddMinutes(-5)
                });
                db.Add(new DocumentOccurrenceTagEntity
                {
                    OccurrenceId = occurrenceId, TagId = ImageTagVocabulary.OverviewId,
                    AppliedByKind = "Staff", AppliedBySubjectId = "test", AppliedAtUtc = now, OperationKey = "overview"
                });
                db.Add(new DocumentContentCacheEntryEntity
                {
                    Id = Guid.NewGuid(), DocumentVersionId = versionId,
                    Variant = ReportPhotoPreparation.KeptVariant(estate.Request.ExpectedSha256, CaseAssetRotation.None, CaseAssetCrop.Full, null),
                    BlobIdentity = "page-picture", VerifiedSha256 = estate.Request.ExpectedSha256,
                    VerifiedSize = 64, ExpiresAtUtc = now.AddDays(14), ConcurrencyToken = Guid.NewGuid()
                });
                await db.SaveChangesAsync();
            }
            await using var scope = estate.Database.CreateAsyncScope();
            var candidates = new EfReportPrintPictureCandidates(scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>(), estate.Clock);
            var slot = Assert.Single(await candidates.ListAsync(5, CancellationToken.None));
            Assert.True(slot.Slot);
            await using (var db = await estate.Database.CreateContextAsync())
            {
                (await db.Cases.Include(item => item.Principal).SingleAsync()).Principal.ReportImages = false;
                await db.SaveChangesAsync();
            }
            Assert.Empty(await candidates.ListAsync(5, CancellationToken.None));
            await using (var db = await estate.Database.CreateContextAsync())
            {
                (await db.Cases.Include(item => item.Principal).SingleAsync()).Principal.ReportImages = true;
                (await db.Set<DocumentVersionEntity>().SingleAsync()).IsCurrent = false;
                await db.SaveChangesAsync();
            }
            Assert.Empty(await candidates.ListAsync(5, CancellationToken.None));
            await using (var db = await estate.Database.CreateContextAsync())
            {
                var version = await db.Set<DocumentVersionEntity>().SingleAsync();
                version.IsCurrent = true;
                version.IsLogicallyRemoved = true;
                await db.SaveChangesAsync();
            }
            Assert.Empty(await candidates.ListAsync(5, CancellationToken.None));
            await using (var db = await estate.Database.CreateContextAsync())
            {
                (await db.Set<DocumentVersionEntity>().SingleAsync()).IsLogicallyRemoved = false;
                var occurrence = await db.Set<DocumentOccurrenceEntity>().SingleAsync();
                occurrence.RotationDegrees = 90;
                occurrence.PreparedAtUtc = now;
                await db.SaveChangesAsync();
            }
            var changed = await candidates.ListAsync(5, CancellationToken.None);
            Assert.Equal(2, changed.Count);
            Assert.All(changed, item => Assert.Equal(CaseAssetRotation.Clockwise90, item.Rotation));
            await using (var db = await estate.Database.CreateContextAsync())
            {
                for (var index = 0; index < 2; index++)
                {
                    float? height = index == 0 ? null : ReportChrome.LeadSlotHeight;
                    db.Add(new DocumentContentCacheEntryEntity
                    {
                        Id = Guid.NewGuid(), DocumentVersionId = versionId,
                        Variant = ReportPhotoPreparation.KeptVariant(estate.Request.ExpectedSha256, CaseAssetRotation.Clockwise90, CaseAssetCrop.Full, height),
                        BlobIdentity = index == 0 ? "rotated-page" : "rotated-slot", VerifiedSha256 = estate.Request.ExpectedSha256,
                        VerifiedSize = 64, ExpiresAtUtc = now.AddDays(14).AddMinutes(1), ConcurrencyToken = Guid.NewGuid()
                    });
                }
                await db.SaveChangesAsync();
            }
            Assert.Empty(await candidates.ListAsync(5, CancellationToken.None));
            await using (var db = await estate.Database.CreateContextAsync())
            {
                (await db.Set<DocumentOccurrenceEntity>().SingleAsync()).InReport = false;
                await db.SaveChangesAsync();
            }
            Assert.Empty(await candidates.ListAsync(5, CancellationToken.None));
            await using (var db = await estate.Database.CreateContextAsync())
            {
                var occurrence = await db.Set<DocumentOccurrenceEntity>().SingleAsync();
                occurrence.InReport = true;
                (await db.Set<DocumentVersionEntity>().SingleAsync()).CreatedAtUtc = now.AddDays(-31);
                await db.SaveChangesAsync();
            }
            Assert.Empty(await candidates.ListAsync(5, CancellationToken.None));
        }
    }

    /// <summary>
    /// The first look reads every in-report image of the 30 days, in one read
    /// however many of the listed images turn out to have their pictures.
    /// When it finds nothing to prepare, the looks of the next 15 minutes read
    /// only what was filed, edited or marked Overview in the last 20 minutes:
    /// an older image that has lost its picture waits for the next whole look,
    /// a newly filed one does not, and a whole look that finds work is
    /// followed by another.
    /// </summary>
    [Fact]
    public async Task PrintPictureCandidatesLookAtEveryImageWhenDueAndAtRecentOnesEachTime()
    {
        var image = TransparentPng(width: 960, height: 480);
        var estate = await Estate.CreateDocumentAsync(image, "image/png");
        await using (estate)
        {
            var now = estate.Clock.GetUtcNow();
            var kept = ReportPhotoPreparation.KeptVariant(
                estate.Request.ExpectedSha256, CaseAssetRotation.None, CaseAssetCrop.Full, null);
            // Forty images filed two hours ago and rotated an hour ago, after
            // their pictures were kept: the count lists each one, and each one
            // has its picture.
            List<Guid> older = [];
            for (var ordinal = 10; ordinal < 50; ordinal++)
            {
                var versionId = await AddImageVersionAsync(estate, ordinal, now.AddHours(-2), withPlainThumbnail: false);
                older.Add(versionId);
                await AddInReportImageAsync(estate, versionId, $"older-{ordinal}", now.AddHours(-1));
                await using var db = await estate.Database.CreateContextAsync();
                db.Add(new DocumentContentCacheEntryEntity
                {
                    Id = Guid.NewGuid(), DocumentVersionId = versionId, Variant = kept,
                    BlobIdentity = $"older-picture-{ordinal}", VerifiedSha256 = estate.Request.ExpectedSha256,
                    VerifiedSize = 64, ExpiresAtUtc = now.AddHours(-1).AddDays(14).AddMinutes(-1),
                    ConcurrencyToken = Guid.NewGuid()
                });
                await db.SaveChangesAsync();
            }
            var commands = new SqlStatementCounter();
            var candidates = new EfReportPrintPictureCandidates(
                new PooledDbContextFactory<PegasusDbContext>(
                    new DbContextOptionsBuilder<PegasusDbContext>()
                        .UseSqlServer(estate.Database.ConnectionString)
                        .AddInterceptors(commands)
                        .Options),
                estate.Clock);

            // The whole look: one read of the images and one of their pictures.
            Assert.Empty(await candidates.ListAsync(5, CancellationToken.None));
            Assert.Equal(1, commands.CountMentioning("[DocumentVersions]"));
            Assert.Equal(2, commands.Count);
            var wholeStatement = Assert.Single(commands.ReaderStatements, statement => statement.Contains("[DocumentVersions]", StringComparison.Ordinal));
            Assert.Contains("-- Print picture sweep: whole", wholeStatement, StringComparison.Ordinal);

            // An older image loses its picture. The looks until the next whole
            // look read no older image.
            var lost = older[7];
            await using (var db = await estate.Database.CreateContextAsync())
            {
                await db.Set<DocumentContentCacheEntryEntity>()
                    .Where(entry => entry.DocumentVersionId == lost)
                    .ExecuteDeleteAsync();
            }
            commands.Reset();
            Assert.Empty(await candidates.ListAsync(5, CancellationToken.None));
            Assert.True(commands.Count <= 3, commands.Describe());
            Assert.All(commands.Reads, read => Assert.Equal(0, read.Rows));
            var filedStatement = Assert.Single(commands.ReaderStatements, statement => statement.Contains("-- Print picture sweep: recent filed", StringComparison.Ordinal));
            Assert.NotEqual(wholeStatement, filedStatement);

            // A newly filed image is listed by the next look.
            var filed = await AddImageVersionAsync(estate, 60, now, withPlainThumbnail: false);
            await AddInReportImageAsync(estate, filed, "filed-now", preparedAtUtc: null);
            Assert.Equal(filed, Assert.Single(await candidates.ListAsync(5, CancellationToken.None)).VersionId);
            await using (var db = await estate.Database.CreateContextAsync())
            {
                db.Add(new DocumentContentCacheEntryEntity
                {
                    Id = Guid.NewGuid(), DocumentVersionId = filed, Variant = kept,
                    BlobIdentity = "filed-now-picture", VerifiedSha256 = estate.Request.ExpectedSha256,
                    VerifiedSize = 64, ExpiresAtUtc = now.AddDays(14), ConcurrencyToken = Guid.NewGuid()
                });
                await db.SaveChangesAsync();
            }
            Assert.Empty(await candidates.ListAsync(5, CancellationToken.None));

            // The next whole look lists the older image, and so does the look
            // after it, because a whole look that found work is not left to stand.
            estate.Clock.Advance(WholeLook.Interval);
            Assert.Equal(lost, Assert.Single(await candidates.ListAsync(5, CancellationToken.None)).VersionId);
            Assert.Equal(lost, Assert.Single(await candidates.ListAsync(5, CancellationToken.None)).VersionId);
        }
    }

    /// <summary>
    /// A change that leaves an image's picture as it is does not list the
    /// image while its picture is kept: staff putting it in the report, and a
    /// save that gives it a page of its own, leave when it was prepared alone,
    /// so a look reads no image. An image put in the report that has no
    /// picture is stamped, so the next minute's look lists it, and it is not
    /// listed again once its picture is kept. A rotation moves the stamp too,
    /// so the picture kept before is not counted and the image is listed.
    /// </summary>
    [Fact]
    public async Task PrintPictureCandidatesDoNotListAnImagePutInTheReportAfterItsPictureWasKept()
    {
        var image = TransparentPng(width: 960, height: 480);
        var estate = await Estate.CreateDocumentAsync(image, "image/png");
        await using (estate)
        {
            // The commands read the system clock, so the picture's time and
            // the sweep's clock are the system's too.
            var now = DateTimeOffset.UtcNow;
            var caseId = estate.Request.CaseId!.Value;
            var versionId = estate.Request.VersionId!.Value;
            var occurrenceId = Guid.NewGuid();
            var kept = ReportPhotoPreparation.KeptVariant(
                estate.Request.ExpectedSha256, CaseAssetRotation.None, CaseAssetCrop.Full, null);
            await using (var db = await estate.Database.CreateContextAsync())
            {
                (await db.Set<DocumentVersionEntity>().SingleAsync()).CreatedAtUtc = now.AddHours(-2);
                db.Add(new DocumentOccurrenceEntity
                {
                    Id = occurrenceId, CaseId = caseId,
                    DocumentId = estate.Request.DocumentId!.Value, VersionId = versionId,
                    Ordinal = 1, SourceOccurrenceIdentity = "kept-then-in-report", OperationKey = "kept-then-in-report",
                    SemanticRole = DocumentSemanticRole.Image, Source = DocumentSource.StaffUpload,
                    RecordedAtUtc = now.AddHours(-2), InReport = false
                });
                db.Add(new CaseWorkflowEntity
                {
                    CaseId = caseId, State = "NotReady", Version = 0, ConcurrencyToken = Guid.NewGuid()
                });
                // Kept an hour ago: a picture counts only from the moment the
                // image was last prepared.
                db.Add(new DocumentContentCacheEntryEntity
                {
                    Id = Guid.NewGuid(), DocumentVersionId = versionId, Variant = kept,
                    BlobIdentity = "kept-an-hour-ago", VerifiedSha256 = estate.Request.ExpectedSha256,
                    VerifiedSize = 64, ExpiresAtUtc = now.AddHours(-1).Add(CachedDocumentContentStore.IdleLifetime),
                    ConcurrencyToken = Guid.NewGuid()
                });
                await db.SaveChangesAsync();
            }
            var commands = new SqlStatementCounter();
            var factory = new PooledDbContextFactory<PegasusDbContext>(
                new DbContextOptionsBuilder<PegasusDbContext>()
                    .UseSqlServer(estate.Database.ConnectionString)
                    .AddInterceptors(commands)
                    .Options);

            // A whole look of its own, so that an image is reached whatever
            // was filed or edited: its one statement reads no image.
            async Task AssertWholeLookReadsNoImage()
            {
                commands.Reset();
                Assert.Empty(await new EfReportPrintPictureCandidates(factory, TimeProvider.System)
                    .ListAsync(5, CancellationToken.None));
                Assert.Equal(0, Assert.Single(commands.Reads).Rows);
            }

            async Task<CaseAssetPreparation> SaveAsync(long expectedVersion, CaseAssetRotation rotation, DateTimeOffset preparedAt)
            {
                await using var db = await estate.Database.CreateContextAsync();
                var workflow = await db.CaseWorkflows.SingleAsync(item => item.CaseId == caseId);
                var saved = await EfCaseAssetPreparationStore.PrepareSaveAsync(
                    db, workflow,
                    new SaveCaseAssetPreparationRequest(
                        caseId, workflow.Version, estate.Request.Actor, $"prepare:{Guid.NewGuid():N}",
                        "Gave the image a page of its own.", "lease",
                        [new(occurrenceId, expectedVersion, null, rotation, CaseAssetCrop.Full, FullPage: true)]),
                    preparedAt, CancellationToken.None);
                await db.SaveChangesAsync();
                return Assert.Single(saved, item => item.OccurrenceId == occurrenceId);
            }

            // This database composes no document surface, so the store is
            // built as its own registration builds it.
            await using var scope = estate.Database.CreateAsyncScope();
            using var cache = TimeProviderMemoryCache.Create(TimeProvider.System);
            ISetCaseImageInReport setInReport = new EfDocumentCustodyStore(
                scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
                contentStore: null!,
                TimeProvider.System,
                cache);
            var leases = scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>();
            var actor = estate.Request.Actor;

            async Task PutInReportAsync(Guid imageOccurrenceId)
            {
                // A lease is issued at the Case's current version; only a
                // version from the future is refused.
                var lease = await leases.ClaimAsync(
                    new(caseId, 0, actor, $"in-report-lease:{Guid.NewGuid():N}"), CancellationToken.None);
                await setInReport.ExecuteAsync(
                    new(caseId, imageOccurrenceId, true, actor, $"in-report:{Guid.NewGuid():N}", lease.Version, lease.Token),
                    CancellationToken.None);
            }

            await PutInReportAsync(occurrenceId);
            await using (var db = await estate.Database.CreateContextAsync())
            {
                var occurrence = await db.Set<DocumentOccurrenceEntity>().AsNoTracking().SingleAsync();
                Assert.True(occurrence.InReport);
                Assert.Equal(1, occurrence.PreparationVersion);
                Assert.Null(occurrence.PreparedAtUtc);
            }
            await AssertWholeLookReadsNoImage();

            Assert.Null((await SaveAsync(1, CaseAssetRotation.None, DateTimeOffset.UtcNow)).PreparedAtUtc);
            await AssertWholeLookReadsNoImage();

            // A whole look that found nothing stands for 15 minutes: the
            // looks until then are the recent ones, three statements.
            var recent = new EfReportPrintPictureCandidates(factory, TimeProvider.System);
            commands.Reset();
            Assert.Empty(await recent.ListAsync(5, CancellationToken.None));
            Assert.Equal(1, commands.CountMentioning("[DocumentVersions]"));

            // An image filed two hours ago and never in the report has no
            // picture.
            var withoutPicture = await AddImageVersionAsync(estate, 60, now.AddHours(-2), withPlainThumbnail: false);
            await AddInReportImageAsync(estate, withoutPicture, "never-in-report", preparedAtUtc: null);
            Guid withoutPictureOccurrenceId;
            await using (var db = await estate.Database.CreateContextAsync())
            {
                var added = await db.Set<DocumentOccurrenceEntity>().SingleAsync(item => item.VersionId == withoutPicture);
                added.InReport = false;
                withoutPictureOccurrenceId = added.Id;
                await db.SaveChangesAsync();
            }
            await PutInReportAsync(withoutPictureOccurrenceId);
            commands.Reset();
            var listed = Assert.Single(await recent.ListAsync(5, CancellationToken.None));
            Assert.Equal(withoutPicture, listed.VersionId);
            Assert.Equal(3, commands.CountMentioning("[DocumentVersions]"));

            // The picture the sweep then keeps is written after the stamp,
            // so the image is not listed again.
            await using (var db = await estate.Database.CreateContextAsync())
            {
                db.Add(new DocumentContentCacheEntryEntity
                {
                    Id = Guid.NewGuid(), DocumentVersionId = withoutPicture, Variant = kept,
                    BlobIdentity = "kept-after-in-report", VerifiedSha256 = estate.Request.ExpectedSha256,
                    VerifiedSize = 64, ExpiresAtUtc = DateTimeOffset.UtcNow.AddDays(14).AddMinutes(1),
                    ConcurrencyToken = Guid.NewGuid()
                });
                await db.SaveChangesAsync();
            }
            commands.Reset();
            Assert.Empty(await recent.ListAsync(5, CancellationToken.None));
            Assert.Equal(3, commands.CountMentioning("[DocumentVersions]"));

            var rotatedAt = DateTimeOffset.UtcNow;
            Assert.Equal(rotatedAt, (await SaveAsync(2, CaseAssetRotation.Clockwise90, rotatedAt)).PreparedAtUtc);
            commands.Reset();
            var rotated = Assert.Single(await new EfReportPrintPictureCandidates(factory, TimeProvider.System)
                .ListAsync(5, CancellationToken.None));
            Assert.Equal(versionId, rotated.VersionId);
            Assert.Equal(CaseAssetRotation.Clockwise90, rotated.Rotation);
        }
    }

    /// <summary>Puts the version in the report as an image of the estate's Case.</summary>
    private static async Task AddInReportImageAsync(
        Estate estate, Guid versionId, string operationKey, DateTimeOffset? preparedAtUtc)
    {
        await using var db = await estate.Database.CreateContextAsync();
        db.Add(new DocumentOccurrenceEntity
        {
            Id = Guid.NewGuid(), CaseId = estate.Request.CaseId!.Value,
            DocumentId = await db.Set<DocumentVersionEntity>()
                .Where(version => version.Id == versionId)
                .Select(version => version.DocumentId)
                .SingleAsync(),
            VersionId = versionId, Ordinal = 1,
            SourceOccurrenceIdentity = operationKey, OperationKey = operationKey,
            SemanticRole = DocumentSemanticRole.Image, Source = DocumentSource.StaffUpload,
            RecordedAtUtc = preparedAtUtc ?? estate.Clock.GetUtcNow(), PreparedAtUtc = preparedAtUtc
        });
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Adds more document versions to the estate's Case, each in a document of
    /// its own, and returns every version the Case now holds, the estate's own
    /// first, with the bytes each holds.
    /// </summary>
    private static async Task<List<(ReadLogicalDocumentVersionRequest Request, byte[] Bytes)>> AddVersionsAsync(
        Estate estate, params string[] texts)
    {
        var images = new List<(ReadLogicalDocumentVersionRequest Request, byte[] Bytes)>();
        var first = estate.Request;
        await using (var db = await estate.Database.CreateContextAsync())
        {
            images.Add((first, Encoding.UTF8.GetBytes("first pinned image")));
            var ordinal = 1;
            foreach (var text in texts)
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                var document = new CaseDocumentEntity
                {
                    Id = Guid.NewGuid(), CaseId = first.CaseId!.Value, Ordinal = ++ordinal,
                    SourceOccurrenceIdentity = $"document-cache-{ordinal}"
                };
                var version = new DocumentVersionEntity
                {
                    Id = Guid.NewGuid(), DocumentId = document.Id, Version = 1,
                    FileName = $"image-{ordinal}.bin", MediaType = "application/octet-stream",
                    ContentLength = bytes.Length, Sha256 = hash,
                    BoxFileId = $"box-file-{ordinal}", BoxVersionId = $"box-version-{ordinal}",
                    CustodyStatus = DocumentCustodyStatus.Confirmed, CreatedAtUtc = DateTimeOffset.UtcNow,
                    CreatedBy = "test", IsCurrent = true
                };
                db.AddRange(document, version);
                images.Add((
                    first with
                    {
                        DocumentId = document.Id, VersionId = version.Id,
                        ExpectedSha256 = hash, ExpectedContentLength = bytes.Length
                    },
                    bytes));
            }
            await db.SaveChangesAsync();
        }
        return images;
    }

    private static DocumentContentCacheKey KeyOf(ReadLogicalDocumentVersionRequest request) =>
        request.VersionId is { } versionId
            ? DocumentContentCacheKey.ForVersion(versionId)
            : DocumentContentCacheKey.ForIntakeAsset(request.IntakeAssetId!.Value);

    [Fact]
    public async Task APlainThumbnailIsKeptThirtyDaysAndAPreparedOneADay()
    {
        var estate = await Estate.CreateDocumentAsync("thumbnail lifetimes"u8.ToArray());
        await using (estate)
        {
            var versionId = estate.Request.VersionId!.Value;
            var prepared = CaseDocumentThumbnails.VariantToken(CaseAssetRotation.Clockwise90, null);
            await using var scope = estate.Database.CreateAsyncScope();
            var cache = new DocumentThumbnailCache(
                scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
                new CacheContainer(estate.Blob),
                estate.Clock);

            await cache.WriteAsync(versionId, DocumentThumbnailCache.Variant, "plain rendering"u8.ToArray(), CancellationToken.None);
            await using (var db = await estate.Database.CreateContextAsync())
            {
                var plain = await db.Set<DocumentContentCacheEntryEntity>().SingleAsync();
                Assert.Equal(DocumentThumbnailCache.Variant, plain.Variant);
                Assert.Equal(estate.Clock.GetUtcNow().AddDays(30), plain.ExpiresAtUtc);
                db.Remove(plain);
                await db.SaveChangesAsync();
            }
            estate.Blob.Content = null;

            await cache.WriteAsync(versionId, prepared, "prepared rendering"u8.ToArray(), CancellationToken.None);
            await using var verify = await estate.Database.CreateContextAsync();
            var entry = await verify.Set<DocumentContentCacheEntryEntity>().SingleAsync();
            Assert.Equal(prepared, entry.Variant);
            Assert.Equal(estate.Clock.GetUtcNow().AddHours(24), entry.ExpiresAtUtc);
        }
    }

    /// <summary>
    /// The Worker's sweep makes the plain thumbnail of a newly filed image as
    /// the system worker, and a version that now has one is not a candidate
    /// again. One that cannot be rendered is not offered again for a day.
    /// </summary>
    [Fact]
    public async Task TheThumbnailSweepMakesEachNewImageThumbnailOnceAndLeavesUnrenderableOnesForADay()
    {
        var image = TransparentPng(width: 960, height: 480);
        var estate = await Estate.CreateDocumentAsync(image, "image/png");
        await using (estate)
        {
            await using (var db = await estate.Database.CreateContextAsync())
            {
                (await db.Set<DocumentVersionEntity>().SingleAsync()).CreatedAtUtc =
                    estate.Clock.GetUtcNow().AddHours(-1);
                await db.SaveChangesAsync();
            }
            await using var scope = estate.Database.CreateAsyncScope();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            var cache = new DocumentThumbnailCache(factory, new CacheContainer(estate.Blob), estate.Clock);
            var source = new ImmediateSource(image);
            var sweep = new PrepareDocumentThumbnails(
                new EfDocumentThumbnailCandidates(factory, estate.Clock),
                new CaseDocumentThumbnailReader(source, cache));

            var first = await sweep.ExecuteAsync(5, CancellationToken.None);

            Assert.Equal(new PrepareDocumentThumbnailsResult(1, 1, 0, 0, null), first);
            Assert.Equal(ActorKind.SystemWorker, Assert.Single(source.Actors).Kind);
            await using (var db = await estate.Database.CreateContextAsync())
            {
                var thumbnail = await db.Set<DocumentContentCacheEntryEntity>().SingleAsync();
                Assert.Equal(DocumentThumbnailCache.Variant, thumbnail.Variant);
                Assert.Equal(estate.Request.VersionId, thumbnail.DocumentVersionId);
            }
            estate.Clock.Advance(TimeSpan.FromDays(2));
            Assert.Equal(0, (await sweep.ExecuteAsync(5, CancellationToken.None)).Candidates);

            // Bytes the renderer cannot decode: tried once, then left for a day.
            await using (var db = await estate.Database.CreateContextAsync())
            {
                db.RemoveRange(db.Set<DocumentContentCacheEntryEntity>());
                await db.SaveChangesAsync();
            }
            var unrenderable = new PrepareDocumentThumbnails(
                new EfDocumentThumbnailCandidates(factory, estate.Clock),
                new CaseDocumentThumbnailReader(new ImmediateSource("not an image"u8.ToArray()), cache));
            Assert.Equal(
                new PrepareDocumentThumbnailsResult(1, 0, 1, 0, null),
                await unrenderable.ExecuteAsync(5, CancellationToken.None));
            Assert.Equal(0, (await unrenderable.ExecuteAsync(5, CancellationToken.None)).Candidates);
            estate.Clock.Advance(TimeSpan.FromDays(1).Add(TimeSpan.FromMinutes(1)));
            Assert.Equal(1, (await unrenderable.ExecuteAsync(5, CancellationToken.None)).Candidates);
        }
    }

    /// <summary>
    /// The Worker's sweep makes one new Word document's PDF rendering as the
    /// system worker through the viewer's own renderer: a version Box was
    /// still making it for is tried once more the next run and then left for
    /// a day, the made rendering ends it, and the first staff view that
    /// follows asks Box nothing.
    /// </summary>
    [Fact]
    public async Task WorkerWarmsWordOnce()
    {
        var estate = await Estate.CreateDocumentAsync(
            "a Word letter as filed"u8.ToArray(), IntakeUploadFilePolicy.DocxMediaType);
        await using (estate)
        {
            var versionId = estate.Request.VersionId!.Value;
            await SeedWordOccurrenceAsync(estate);
            var box = WordRepresentationBox();
            await using var scope = estate.Database.CreateAsyncScope();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            var reader = new CaseDocumentPdfRenditionReader(
                PdfRepresentationStore(estate, factory, box),
                new DocumentThumbnailCache(factory, new CacheContainer(estate.Blob), estate.Clock));
            var sweep = new PrepareWordPreviews(new EfDocumentThumbnailCandidates(factory, estate.Clock), reader);

            // Box still making it: tried again the next run, once, then left.
            box.ContentStatus = HttpStatusCode.Accepted;
            Assert.Equal(new PrepareWordPreviewsResult(1, 0, 1, 0, 0, null), await sweep.ExecuteAsync());
            Assert.Equal(new PrepareWordPreviewsResult(1, 0, 1, 0, 0, null), await sweep.ExecuteAsync());
            Assert.Equal(new PrepareWordPreviewsResult(0, 0, 0, 0, 0, null), await sweep.ExecuteAsync());
            await using (var db = await estate.Database.CreateContextAsync())
            {
                Assert.Empty(await db.Set<DocumentContentCacheEntryEntity>().ToArrayAsync());
            }

            // A day later it is offered again and Box has made it.
            estate.Clock.Advance(TimeSpan.FromDays(1).Add(TimeSpan.FromMinutes(1)));
            await using (var db = await estate.Database.CreateContextAsync())
            {
                (await db.Set<DocumentVersionEntity>().SingleAsync()).CreatedAtUtc =
                    estate.Clock.GetUtcNow().AddHours(-1);
                await db.SaveChangesAsync();
            }
            box.ContentStatus = HttpStatusCode.OK;
            Assert.Equal(new PrepareWordPreviewsResult(1, 1, 0, 0, 0, null), await sweep.ExecuteAsync());
            await using (var db = await estate.Database.CreateContextAsync())
            {
                var rendering = await db.Set<DocumentContentCacheEntryEntity>().SingleAsync();
                Assert.Equal(CaseDocumentPreviews.RenditionVariant, rendering.Variant);
                Assert.Equal(versionId, rendering.DocumentVersionId);
            }
            Assert.Equal(new PrepareWordPreviewsResult(0, 0, 0, 0, 0, null), await sweep.ExecuteAsync());

            // The first staff view reads the kept copy: no further Box request.
            var asked = box.Requests.Count;
            var preview = WordPreview(estate, IntakeUploadFilePolicy.DocxMediaType, "letter.docx");
            Assert.Equal(box.Rendering, await reader.RenderAsync(estate.Request.Actor, preview, CancellationToken.None));
            Assert.Equal(asked, box.Requests.Count);
        }
    }

    /// <summary>
    /// A rendering the cache refused to keep is not a prepared one: the first
    /// view would ask Box again. It is the version's failure, set aside for a
    /// day, and the next run reaches the next file.
    /// </summary>
    [Fact]
    public async Task ARenderingTheCacheCouldNotKeepIsAFailureAndNotPrepared()
    {
        var estate = await Estate.CreateDocumentAsync(
            "a Word letter as filed"u8.ToArray(), IntakeUploadFilePolicy.DocxMediaType);
        await using (estate)
        {
            await SeedWordOccurrenceAsync(estate);
            var box = WordRepresentationBox();
            await using var scope = estate.Database.CreateAsyncScope();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            var reader = new CaseDocumentPdfRenditionReader(
                PdfRepresentationStore(estate, factory, box),
                new DocumentThumbnailCache(factory, new CacheContainer(estate.Blob), estate.Clock));
            var sweep = new PrepareWordPreviews(new EfDocumentThumbnailCandidates(factory, estate.Clock), reader);

            estate.Blob.FailUploads = true;
            Assert.Equal(
                new PrepareWordPreviewsResult(1, 0, 0, 0, 1, nameof(IOException)),
                await sweep.ExecuteAsync());
            await using (var db = await estate.Database.CreateContextAsync())
            {
                Assert.Empty(await db.Set<DocumentContentCacheEntryEntity>().ToArrayAsync());
            }
            Assert.Equal(new PrepareWordPreviewsResult(0, 0, 0, 0, 0, null), await sweep.ExecuteAsync());
        }
    }

    /// <summary>
    /// A version that gave up its place (its attempt ended with the run's
    /// budget, or it was set aside) no longer comes first: the next run lists
    /// the next Word file.
    /// </summary>
    [Fact]
    public async Task ASetAsideRetryLeavesTheNextWordFileFirst()
    {
        var estate = await Estate.CreateDocumentAsync(
            "a Word letter as filed"u8.ToArray(), IntakeUploadFilePolicy.DocxMediaType);
        await using (estate)
        {
            var newest = estate.Request.VersionId!.Value;
            await SeedWordOccurrenceAsync(estate);
            var older = await AddWordVersionAsync(estate);
            await using var scope = estate.Database.CreateAsyncScope();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            var candidates = new EfDocumentThumbnailCandidates(factory, estate.Clock);

            Assert.Equal(newest, (await candidates.ListWordAsync(CancellationToken.None))!.VersionId);
            candidates.RetryWord(newest);
            var retried = (await candidates.ListWordAsync(CancellationToken.None))!;
            Assert.Equal(newest, retried.VersionId);
            Assert.True(retried.IsRetry);

            candidates.Defer(newest);
            var next = (await candidates.ListWordAsync(CancellationToken.None))!;
            Assert.Equal(older, next.VersionId);
            Assert.False(next.IsRetry);
        }
    }

    /// <summary>
    /// Only a confirmed, current, unremoved Word version held in Box, within
    /// the admitted length and the cache's lifetime, is a candidate: Word by
    /// its media type, or by its name where it arrived as octet-stream.
    /// </summary>
    [Theory]
    [InlineData("word-media-type", "w.bin", "application/msword", true, null)]
    [InlineData("octet-stream-docx-name", "w.docx", "application/octet-stream", true, null)]
    [InlineData("octet-stream-doc-name", "w.doc", "application/octet-stream", true, null)]
    [InlineData("octet-stream-other-name", "w.bin", "application/octet-stream", false, null)]
    [InlineData("pdf", "w.docx", "application/pdf", false, null)]
    [InlineData("image", "w.docx", "image/png", false, null)]
    [InlineData("not-current", "w.docx", "application/msword", false, "current")]
    [InlineData("removed", "w.docx", "application/msword", false, "removed")]
    [InlineData("pending-custody", "w.docx", "application/msword", false, "pending")]
    [InlineData("no-box-file", "w.docx", "application/msword", false, "boxfile")]
    [InlineData("no-box-version", "w.docx", "application/msword", false, "boxversion")]
    [InlineData("empty", "w.docx", "application/msword", false, "empty")]
    [InlineData("too-long", "w.docx", "application/msword", false, "long")]
    [InlineData("filed-long-ago", "w.docx", "application/msword", false, "old")]
    [InlineData("live-rendering", "w.docx", "application/msword", false, "rendered")]
    public async Task OnlyAWordVersionWithNoLiveRenderingIsACandidate(
        string row, string fileName, string mediaType, bool listed, string? change)
    {
        _ = row;
        var estate = await Estate.CreateDocumentAsync("word document"u8.ToArray(), mediaType);
        await using (estate)
        {
            await SeedWordOccurrenceAsync(estate);
            await using var scope = estate.Database.CreateAsyncScope();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using (var db = await estate.Database.CreateContextAsync())
            {
                var version = await db.Set<DocumentVersionEntity>().SingleAsync();
                version.FileName = fileName;
                switch (change)
                {
                    case "current": version.IsCurrent = false; break;
                    case "removed": version.IsLogicallyRemoved = true; break;
                    case "pending": version.CustodyStatus = DocumentCustodyStatus.Pending; break;
                    case "boxfile": version.BoxFileId = null; break;
                    case "boxversion": version.BoxVersionId = null; break;
                    case "empty": version.ContentLength = 0; break;
                    case "long": version.ContentLength = IntakeEnvelopeLimits.MaximumContentLength + 1L; break;
                    case "old": version.CreatedAtUtc = estate.Clock.GetUtcNow().AddDays(-31); break;
                }
                await db.SaveChangesAsync();
            }
            if (change == "rendered")
            {
                var cache = new DocumentThumbnailCache(factory, new CacheContainer(estate.Blob), estate.Clock);
                await cache.WriteAsync(
                    estate.Request.VersionId!.Value,
                    CaseDocumentPreviews.RenditionVariant,
                    "pdf"u8.ToArray(),
                    CancellationToken.None);
            }

            var candidate = await new EfDocumentThumbnailCandidates(factory, estate.Clock)
                .ListWordAsync(CancellationToken.None);

            Assert.Equal(listed, candidate is not null);
            if (candidate is not null)
            {
                Assert.Equal(estate.Request.VersionId, candidate.VersionId);
                Assert.Equal(estate.Request.DocumentId, candidate.DocumentId);
                Assert.Equal(estate.Request.CaseId, candidate.CaseId);
                Assert.False(candidate.IsRetry);
            }
        }
    }

    private static async Task SeedWordOccurrenceAsync(Estate estate)
    {
        await using var db = await estate.Database.CreateContextAsync();
        (await db.Set<DocumentVersionEntity>().SingleAsync()).CreatedAtUtc =
            estate.Clock.GetUtcNow().AddHours(-1);
        db.Add(new DocumentOccurrenceEntity
        {
            Id = Guid.NewGuid(), CaseId = estate.Request.CaseId!.Value,
            DocumentId = estate.Request.DocumentId!.Value, VersionId = estate.Request.VersionId!.Value,
            Ordinal = 1, SourceOccurrenceIdentity = "word-sweep", OperationKey = "word-sweep",
            SemanticRole = DocumentSemanticRole.Instruction, Source = DocumentSource.StaffUpload,
            RecordedAtUtc = estate.Clock.GetUtcNow().AddHours(-1)
        });
        await db.SaveChangesAsync();
    }

    /// <summary>A second, older Word version in the estate's Case, filed in Box under its own ids.</summary>
    private static async Task<Guid> AddWordVersionAsync(Estate estate)
    {
        var documentId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        await using var db = await estate.Database.CreateContextAsync();
        db.Add(new CaseDocumentEntity
        {
            Id = documentId, CaseId = estate.Request.CaseId!.Value, Ordinal = 2,
            SourceOccurrenceIdentity = "document-cache-older"
        });
        db.Add(new DocumentVersionEntity
        {
            Id = versionId, DocumentId = documentId, Version = 1, FileName = "older.docx",
            MediaType = IntakeUploadFilePolicy.DocxMediaType, ContentLength = estate.Request.ExpectedContentLength,
            Sha256 = estate.Request.ExpectedSha256, BoxFileId = "box-file-2", BoxVersionId = "box-version-2",
            CustodyStatus = DocumentCustodyStatus.Confirmed, CreatedAtUtc = estate.Clock.GetUtcNow().AddHours(-2),
            CreatedBy = "test", IsCurrent = true
        });
        db.Add(new DocumentOccurrenceEntity
        {
            Id = Guid.NewGuid(), CaseId = estate.Request.CaseId!.Value, DocumentId = documentId,
            VersionId = versionId, Ordinal = 1, SourceOccurrenceIdentity = "word-sweep-older",
            OperationKey = "word-sweep-older", SemanticRole = DocumentSemanticRole.Instruction,
            Source = DocumentSource.StaffUpload, RecordedAtUtc = estate.Clock.GetUtcNow().AddHours(-2)
        });
        await db.SaveChangesAsync();
        return versionId;
    }

    /// <summary>
    /// The sweep also makes a photograph's saved rotation and crop under its
    /// own variant, once: a version whose plain thumbnail is cached is still
    /// listed for a saved variant that is not, a changed crop is a new
    /// variant, and a variant saved longer ago than a prepared thumbnail
    /// lives unviewed is left to its first view.
    /// </summary>
    [Fact]
    public async Task TheThumbnailSweepAlsoMakesASavedRotationAndCropOncePerVariant()
    {
        var image = TransparentPng(width: 960, height: 480);
        var estate = await Estate.CreateDocumentAsync(image, "image/png");
        await using (estate)
        {
            var now = estate.Clock.GetUtcNow();
            var occurrenceId = Guid.NewGuid();
            await using (var db = await estate.Database.CreateContextAsync())
            {
                (await db.Set<DocumentVersionEntity>().SingleAsync()).CreatedAtUtc = now.AddHours(-1);
                db.Add(new DocumentOccurrenceEntity
                {
                    Id = occurrenceId, CaseId = estate.Request.CaseId!.Value,
                    DocumentId = estate.Request.DocumentId!.Value, VersionId = estate.Request.VersionId!.Value,
                    Ordinal = 1, SourceOccurrenceIdentity = "saved-variant", OperationKey = "saved-variant",
                    SemanticRole = DocumentSemanticRole.Image, Source = DocumentSource.StaffUpload,
                    RecordedAtUtc = now.AddHours(-1), PreparedAtUtc = now.AddMinutes(-5),
                    RotationDegrees = 90, CropLeft = 0.25m, CropTop = 0m, CropWidth = 0.5m, CropHeight = 1m
                });
                await db.SaveChangesAsync();
            }
            await using var scope = estate.Database.CreateAsyncScope();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            // One blob for each name: the plain and the saved variant are two objects.
            var cache = new DocumentThumbnailCache(factory, new NamedCacheContainer(), estate.Clock);
            var candidates = new EfDocumentThumbnailCandidates(factory, estate.Clock);
            var sweep = new PrepareDocumentThumbnails(
                candidates, new CaseDocumentThumbnailReader(new ImmediateSource(image), cache));
            var saved = CaseDocumentThumbnails.VariantToken(
                CaseAssetRotation.Clockwise90, new CaseAssetCrop(0.25m, 0m, 0.5m, 1m));

            // The plain rendering first, then the saved variant, and the run's
            // size bounds the two together.
            var listed = await candidates.ListAsync(5, CancellationToken.None);
            Assert.Equal(
                [CaseAssetRotation.None, CaseAssetRotation.Clockwise90],
                listed.Select(candidate => candidate.Rotation));
            Assert.Equal(new CaseAssetCrop(0.25m, 0m, 0.5m, 1m), listed[1].Crop);
            Assert.Single(await candidates.ListAsync(1, CancellationToken.None));

            Assert.Equal(
                new PrepareDocumentThumbnailsResult(2, 2, 0, 0, null),
                await sweep.ExecuteAsync(5, CancellationToken.None));
            await using (var db = await estate.Database.CreateContextAsync())
            {
                Assert.Equal(
                    new[] { DocumentThumbnailCache.Variant, saved }.Order(StringComparer.Ordinal),
                    (await db.Set<DocumentContentCacheEntryEntity>().Select(entry => entry.Variant).ToArrayAsync())
                        .Order(StringComparer.Ordinal));
            }
            Assert.Equal(0, (await sweep.ExecuteAsync(5, CancellationToken.None)).Candidates);

            // A crop changed after the filing, once a prepared thumbnail has
            // been made since the filing, is left to the page's own redraw.
            await using (var db = await estate.Database.CreateContextAsync())
            {
                var occurrence = await db.Set<DocumentOccurrenceEntity>().SingleAsync();
                occurrence.CropLeft = 0.1m;
                occurrence.PreparedAtUtc = now;
                await db.SaveChangesAsync();
            }
            estate.Clock.Advance(WholeLook.Interval);
            Assert.Empty(await candidates.ListAsync(5, CancellationToken.None));

            // Saved longer ago than a prepared thumbnail lives unviewed: left to
            // its first view, so an expired one is not made again for nobody.
            estate.Clock.Advance(TimeSpan.FromHours(25));
            Assert.Empty(await candidates.ListAsync(5, CancellationToken.None));
        }
    }

    /// <summary>
    /// Filing publishes the image's original content to the same cache table
    /// (a long-lived entry under the empty variant), and so does any read that
    /// missed: that entry is not the saved variant's prepared thumbnail, so a
    /// newly filed photograph with a saved rotation and crop is still listed
    /// for it, and a version filed more than a day ago is not.
    /// </summary>
    [Fact]
    public async Task ASavedVariantIsStillListedWhenFilingPublishedTheOriginalContent()
    {
        var image = TransparentPng(width: 960, height: 480);
        var estate = await Estate.CreateDocumentAsync(image, "image/png");
        await using (estate)
        {
            var now = estate.Clock.GetUtcNow();
            await using (var db = await estate.Database.CreateContextAsync())
            {
                var version = await db.Set<DocumentVersionEntity>().SingleAsync();
                version.CreatedAtUtc = now.AddMinutes(-5);
                db.Add(new DocumentOccurrenceEntity
                {
                    Id = Guid.NewGuid(), CaseId = estate.Request.CaseId!.Value,
                    DocumentId = estate.Request.DocumentId!.Value, VersionId = version.Id,
                    Ordinal = 1, SourceOccurrenceIdentity = "filed-with-original", OperationKey = "filed-with-original",
                    SemanticRole = DocumentSemanticRole.Image, Source = DocumentSource.StaffUpload,
                    RecordedAtUtc = now.AddMinutes(-5), PreparedAtUtc = now.AddMinutes(-5),
                    RotationDegrees = 90
                });
                db.Add(new DocumentContentCacheEntryEntity
                {
                    Id = Guid.NewGuid(), DocumentVersionId = version.Id,
                    Variant = CachedDocumentContentStore.OriginalVariant,
                    BlobIdentity = "original-content", VerifiedSha256 = version.Sha256,
                    VerifiedSize = version.ContentLength, ExpiresAtUtc = now.AddDays(14),
                    ConcurrencyToken = Guid.NewGuid()
                });
                await db.SaveChangesAsync();
            }
            await using var scope = estate.Database.CreateAsyncScope();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            var candidates = new EfDocumentThumbnailCandidates(factory, estate.Clock);

            Assert.Equal(
                [CaseAssetRotation.None, CaseAssetRotation.Clockwise90],
                (await candidates.ListAsync(5, CancellationToken.None)).Select(candidate => candidate.Rotation));

            // A day on, the version was not filed within the day: left to its first view.
            estate.Clock.Advance(TimeSpan.FromHours(25));
            Assert.Equal(
                [CaseAssetRotation.None],
                (await candidates.ListAsync(5, CancellationToken.None)).Select(candidate => candidate.Rotation));
        }
    }

    /// <summary>
    /// A saved rotation and crop counts from its filing on the Case: an image
    /// prepared in Image Intake more than a day before it was filed carries
    /// that old preparation time onto the Case, and is still made ahead of its
    /// first view; one not filed within the day is not.
    /// </summary>
    [Fact]
    public async Task ASavedVariantFiledTodayButPreparedLongAgoIsStillMadeAheadOfItsFirstView()
    {
        var image = TransparentPng(width: 960, height: 480);
        var estate = await Estate.CreateDocumentAsync(image, "image/png");
        await using (estate)
        {
            var now = estate.Clock.GetUtcNow();
            await using (var db = await estate.Database.CreateContextAsync())
            {
                (await db.Set<DocumentVersionEntity>().SingleAsync()).CreatedAtUtc = now.AddMinutes(-5);
                db.Add(new DocumentOccurrenceEntity
                {
                    Id = Guid.NewGuid(), CaseId = estate.Request.CaseId!.Value,
                    DocumentId = estate.Request.DocumentId!.Value, VersionId = estate.Request.VersionId!.Value,
                    Ordinal = 1, SourceOccurrenceIdentity = "filed-late", OperationKey = "filed-late",
                    SemanticRole = DocumentSemanticRole.Image, Source = DocumentSource.StaffUpload,
                    RecordedAtUtc = now.AddMinutes(-5), PreparedAtUtc = now.AddHours(-30),
                    RotationDegrees = 90
                });
                await db.SaveChangesAsync();
            }
            await using var scope = estate.Database.CreateAsyncScope();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            var candidates = new EfDocumentThumbnailCandidates(factory, estate.Clock);

            Assert.Equal(
                [CaseAssetRotation.None, CaseAssetRotation.Clockwise90],
                (await candidates.ListAsync(5, CancellationToken.None)).Select(candidate => candidate.Rotation));

            // A day on, neither time is within the day.
            estate.Clock.Advance(TimeSpan.FromHours(25));
            Assert.Equal(
                [CaseAssetRotation.None],
                (await candidates.ListAsync(5, CancellationToken.None)).Select(candidate => candidate.Rotation));
        }
    }

    /// <summary>
    /// A Word document's cached PDF rendering shares the thumbnails' table but
    /// is not a thumbnail: the Word version is never a thumbnail candidate, and
    /// the rendition entry is not read as an image version's plain thumbnail.
    /// </summary>
    [Fact]
    public async Task AWordDocumentsCachedPdfIsNeverAThumbnailCandidateNorAPlainThumbnail()
    {
        var estate = await Estate.CreateDocumentAsync(
            "a Word letter with its PDF cached"u8.ToArray(), IntakeUploadFilePolicy.DocMediaType);
        await using (estate)
        {
            var now = estate.Clock.GetUtcNow();
            var versionId = estate.Request.VersionId!.Value;
            await using (var db = await estate.Database.CreateContextAsync())
            {
                (await db.Set<DocumentVersionEntity>().SingleAsync()).CreatedAtUtc = now.AddHours(-1);
                db.Add(new DocumentContentCacheEntryEntity
                {
                    Id = Guid.NewGuid(), DocumentVersionId = versionId,
                    Variant = CaseDocumentPreviews.RenditionVariant,
                    BlobIdentity = "pdf-rendition", VerifiedSha256 = estate.Request.ExpectedSha256,
                    VerifiedSize = 64, ExpiresAtUtc = now.Add(DocumentThumbnailCache.PlainIdleLifetime),
                    ConcurrencyToken = Guid.NewGuid()
                });
                await db.SaveChangesAsync();
            }
            await using var scope = estate.Database.CreateAsyncScope();
            var candidates = new EfDocumentThumbnailCandidates(
                scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
                estate.Clock);

            Assert.Empty(await candidates.ListAsync(5, CancellationToken.None));

            // The same version as an image: its rendition entry is no plain thumbnail.
            await using (var db = await estate.Database.CreateContextAsync())
            {
                (await db.Set<DocumentVersionEntity>().SingleAsync()).MediaType = "image/png";
                await db.SaveChangesAsync();
            }
            estate.Clock.Advance(WholeLook.Interval);
            var listed = Assert.Single(await candidates.ListAsync(5, CancellationToken.None));
            Assert.Equal(versionId, listed.VersionId);
            Assert.Equal(CaseAssetRotation.None, listed.Rotation);
        }
    }

    /// <summary>
    /// The thumbnail sweep's candidate read is one statement on a tick with
    /// nothing to make, and after an edit to a photograph whose variant the
    /// sweep already made, which is left to the page's redraw and does not
    /// fill a page that asks for more. A tick with a plain and a saved
    /// candidate adds the reads of that page's versions alone: their Case and
    /// content, the saved rotations and the cached variants (#2860).
    /// </summary>
    [Fact]
    public async Task TheThumbnailCandidateReadIsOneStatementOnATick()
    {
        var image = TransparentPng(width: 960, height: 480);
        var estate = await Estate.CreateDocumentAsync(image, "image/png");
        await using (estate)
        {
            await using (var modelContext = await estate.Database.CreateContextAsync())
            {
                var model = modelContext.GetService<IDesignTimeModel>().Model;
                var versions = model.FindEntityType(typeof(DocumentVersionEntity))!;
                var recentVersions = Assert.Single(versions.GetIndexes(), index =>
                    index.Properties.Count == 2
                        && index.Properties[0].Name == nameof(DocumentVersionEntity.CreatedAtUtc)
                        && index.Properties[1].Name == nameof(DocumentVersionEntity.Id));
                Assert.Equal(
                    "[CustodyStatus] = N'Confirmed' AND [IsCurrent] = 1 AND [IsLogicallyRemoved] = 0",
                    recentVersions.GetFilter());
                Assert.Collection(
                    recentVersions.GetIncludeProperties()!,
                    property => Assert.Equal(nameof(DocumentVersionEntity.DocumentId), property),
                    property => Assert.Equal(nameof(DocumentVersionEntity.ContentLength), property),
                    property => Assert.Equal(nameof(DocumentVersionEntity.MediaType), property),
                    property => Assert.Equal(nameof(DocumentVersionEntity.Sha256), property));
            }

            var now = estate.Clock.GetUtcNow();
            var versionId = estate.Request.VersionId!.Value;
            await using (var db = await estate.Database.CreateContextAsync())
            {
                (await db.Set<DocumentVersionEntity>().SingleAsync()).CreatedAtUtc = now.AddDays(-40);
                db.Add(new DocumentOccurrenceEntity
                {
                    Id = Guid.NewGuid(), CaseId = estate.Request.CaseId!.Value,
                    DocumentId = estate.Request.DocumentId!.Value, VersionId = versionId,
                    Ordinal = 1, SourceOccurrenceIdentity = "one-statement", OperationKey = "one-statement",
                    SemanticRole = DocumentSemanticRole.Image, Source = DocumentSource.StaffUpload,
                    RecordedAtUtc = now.AddHours(-1), PreparedAtUtc = now.AddHours(-1),
                    RotationDegrees = 90
                });
                await db.SaveChangesAsync();
            }
            var commands = new SqlStatementCounter();
            var candidates = new EfDocumentThumbnailCandidates(
                new PooledDbContextFactory<PegasusDbContext>(
                    new DbContextOptionsBuilder<PegasusDbContext>()
                        .UseSqlServer(estate.Database.ConnectionString)
                        .AddInterceptors(commands)
                        .Options),
                estate.Clock);

            // The version was filed past the plain thumbnail's lifetime: an empty set.
            Assert.Empty(await candidates.ListAsync(5, CancellationToken.None));
            Assert.Equal(1, commands.Count);

            await using (var db = await estate.Database.CreateContextAsync())
            {
                (await db.Set<DocumentVersionEntity>().SingleAsync()).CreatedAtUtc = now.AddHours(-1);
                await db.SaveChangesAsync();
            }
            estate.Clock.Advance(WholeLook.Interval);
            commands.Reset();
            Assert.Equal(2, (await candidates.ListAsync(5, CancellationToken.None)).Count);
            Assert.True(commands.Count <= 4, commands.Describe());

            // Both thumbnails made, then the photograph is edited: the redraw
            // renders the new variant, and the sweep neither lists it nor
            // reads a second page for it.
            await using (var db = await estate.Database.CreateContextAsync())
            {
                foreach (var variant in new[]
                {
                    DocumentThumbnailCache.Variant,
                    CaseDocumentThumbnails.VariantToken(CaseAssetRotation.Clockwise90, null)
                })
                {
                    db.Add(new DocumentContentCacheEntryEntity
                    {
                        Id = Guid.NewGuid(), DocumentVersionId = versionId, Variant = variant,
                        BlobIdentity = $"made-{variant}", VerifiedSha256 = estate.Request.ExpectedSha256,
                        VerifiedSize = image.Length, ExpiresAtUtc = now.AddHours(24),
                        ConcurrencyToken = Guid.NewGuid()
                    });
                }
                var occurrence = await db.Set<DocumentOccurrenceEntity>().SingleAsync();
                occurrence.RotationDegrees = 180;
                occurrence.PreparedAtUtc = now;
                await db.SaveChangesAsync();
            }
            commands.Reset();
            Assert.Empty(await candidates.ListAsync(5, CancellationToken.None));
            Assert.Equal(1, commands.Count);
        }
    }

    /// <summary>
    /// A tick with nothing to make costs one statement that returns no row,
    /// however many photographs were filed within the plain thumbnail's
    /// lifetime and however large the run: every one of them has its plain
    /// thumbnail, and the recent ones with a saved rotation already have its
    /// thumbnail too. Nothing is read for them one by one.
    /// </summary>
    [Fact]
    public async Task ATickWithEveryThumbnailMadeIsOneStatementThatReturnsNoRow()
    {
        var image = TransparentPng(width: 960, height: 480);
        var estate = await Estate.CreateDocumentAsync(image, "image/png");
        await using (estate)
        {
            var now = estate.Clock.GetUtcNow();
            var rotated = CaseDocumentThumbnails.VariantToken(CaseAssetRotation.Clockwise90, null);
            await using (var db = await estate.Database.CreateContextAsync())
            {
                (await db.Set<DocumentVersionEntity>().SingleAsync()).CreatedAtUtc = now.AddHours(-1);
                db.Add(LiveThumbnail(estate, estate.Request.VersionId!.Value, DocumentThumbnailCache.Variant));
                await db.SaveChangesAsync();
            }
            for (var ordinal = 10; ordinal < 50; ordinal++)
            {
                // Spread over the 30 days, the first two within the last day.
                var versionId = await AddImageVersionAsync(
                    estate, ordinal, now.AddHours(-1 - ((ordinal - 10) * 17)), withPlainThumbnail: true);
                if (ordinal < 12)
                {
                    await using var db = await estate.Database.CreateContextAsync();
                    db.Add(new DocumentOccurrenceEntity
                    {
                        Id = Guid.NewGuid(), CaseId = estate.Request.CaseId!.Value,
                        DocumentId = await db.Set<DocumentVersionEntity>()
                            .Where(version => version.Id == versionId)
                            .Select(version => version.DocumentId)
                            .SingleAsync(),
                        VersionId = versionId, Ordinal = 1,
                        SourceOccurrenceIdentity = $"made-{ordinal}", OperationKey = $"made-{ordinal}",
                        SemanticRole = DocumentSemanticRole.Image, Source = DocumentSource.StaffUpload,
                        RecordedAtUtc = now.AddHours(-1), PreparedAtUtc = now.AddHours(-1),
                        RotationDegrees = 90
                    });
                    db.Add(LiveThumbnail(estate, versionId, rotated));
                    await db.SaveChangesAsync();
                }
            }
            var commands = new SqlStatementCounter();
            var candidates = new EfDocumentThumbnailCandidates(
                new PooledDbContextFactory<PegasusDbContext>(
                    new DbContextOptionsBuilder<PegasusDbContext>()
                        .UseSqlServer(estate.Database.ConnectionString)
                        .AddInterceptors(commands)
                        .Options),
                estate.Clock);

            Assert.Empty(await candidates.ListAsync(5, CancellationToken.None));
            Assert.True(commands.Count <= 1, commands.Describe());
            Assert.All(commands.Reads, read => Assert.Equal(0, read.Rows));

            estate.Clock.Advance(WholeLook.Interval);
            commands.Reset();
            Assert.Empty(await candidates.ListAsync(50, CancellationToken.None));
            Assert.True(commands.Count <= 1, commands.Describe());
        }
    }

    /// <summary>
    /// When a look at every image of the 30 days finds no thumbnail to make,
    /// the looks of the next 15 minutes read only the images filed in the last
    /// 20 minutes: an older image that has lost its thumbnail waits for the
    /// next whole look, a newly filed one does not, and a whole look that
    /// finds work is followed by another.
    /// </summary>
    [Fact]
    public async Task ThumbnailCandidatesLookAtEveryImageWhenDueAndAtNewOnesEachTime()
    {
        var image = TransparentPng(width: 960, height: 480);
        var estate = await Estate.CreateDocumentAsync(image, "image/png");
        await using (estate)
        {
            var now = estate.Clock.GetUtcNow();
            await using (var db = await estate.Database.CreateContextAsync())
            {
                (await db.Set<DocumentVersionEntity>().SingleAsync()).CreatedAtUtc = now.AddHours(-1);
                db.Add(LiveThumbnail(estate, estate.Request.VersionId!.Value, DocumentThumbnailCache.Variant));
                await db.SaveChangesAsync();
            }
            var older = await AddImageVersionAsync(estate, 10, now.AddHours(-2), withPlainThumbnail: true);
            var commands = new SqlStatementCounter();
            var candidates = new EfDocumentThumbnailCandidates(
                new PooledDbContextFactory<PegasusDbContext>(
                    new DbContextOptionsBuilder<PegasusDbContext>()
                        .UseSqlServer(estate.Database.ConnectionString)
                        .AddInterceptors(commands)
                        .Options),
                estate.Clock);
            Assert.Empty(await candidates.ListAsync(5, CancellationToken.None));
            var wholeStatement = Assert.Single(commands.ReaderStatements);
            Assert.Contains("-- Thumbnail sweep: whole", wholeStatement, StringComparison.Ordinal);

            await using (var db = await estate.Database.CreateContextAsync())
            {
                await db.Set<DocumentContentCacheEntryEntity>()
                    .Where(entry => entry.DocumentVersionId == older)
                    .ExecuteDeleteAsync();
            }
            commands.Reset();
            Assert.Empty(await candidates.ListAsync(5, CancellationToken.None));
            Assert.True(commands.Count <= 1, commands.Describe());
            Assert.All(commands.Reads, read => Assert.Equal(0, read.Rows));
            var recentStatement = Assert.Single(commands.ReaderStatements);
            Assert.Contains("-- Thumbnail sweep: recent", recentStatement, StringComparison.Ordinal);
            Assert.NotEqual(wholeStatement, recentStatement);

            var filed = await AddImageVersionAsync(estate, 11, now, withPlainThumbnail: false);
            Assert.Equal(filed, Assert.Single(await candidates.ListAsync(5, CancellationToken.None)).VersionId);
            await using (var db = await estate.Database.CreateContextAsync())
            {
                db.Add(LiveThumbnail(estate, filed, DocumentThumbnailCache.Variant));
                await db.SaveChangesAsync();
            }
            Assert.Empty(await candidates.ListAsync(5, CancellationToken.None));

            estate.Clock.Advance(WholeLook.Interval);
            Assert.Equal(older, Assert.Single(await candidates.ListAsync(5, CancellationToken.None)).VersionId);
            Assert.Equal(older, Assert.Single(await candidates.ListAsync(5, CancellationToken.None)).VersionId);
        }
    }

    /// <summary>
    /// The Word files are looked at in the same way: between two whole looks
    /// an older file with no rendering waits, and a newly filed one is listed
    /// by the next look.
    /// </summary>
    [Fact]
    public async Task WordCandidatesLookAtEveryFileWhenDueAndAtNewOnesEachTime()
    {
        var estate = await Estate.CreateDocumentAsync(
            "a Word letter as filed"u8.ToArray(), IntakeUploadFilePolicy.DocxMediaType);
        await using (estate)
        {
            var filed = estate.Request.VersionId!.Value;
            await SeedWordOccurrenceAsync(estate);
            await using (var db = await estate.Database.CreateContextAsync())
            {
                db.Add(LiveThumbnail(estate, filed, CaseDocumentPreviews.RenditionVariant));
                await db.SaveChangesAsync();
            }
            var commands = new SqlStatementCounter();
            var candidates = new EfDocumentThumbnailCandidates(
                new PooledDbContextFactory<PegasusDbContext>(
                    new DbContextOptionsBuilder<PegasusDbContext>()
                        .UseSqlServer(estate.Database.ConnectionString)
                        .AddInterceptors(commands)
                        .Options),
                estate.Clock);
            Assert.Null(await candidates.ListWordAsync(CancellationToken.None));
            var wholeStatement = Assert.Single(commands.ReaderStatements);
            Assert.Contains("-- Word rendering sweep: whole", wholeStatement, StringComparison.Ordinal);

            var older = await AddWordVersionAsync(estate);
            commands.Reset();
            Assert.Null(await candidates.ListWordAsync(CancellationToken.None));
            var recentStatement = Assert.Single(commands.ReaderStatements);
            Assert.Contains("-- Word rendering sweep: recent", recentStatement, StringComparison.Ordinal);
            Assert.NotEqual(wholeStatement, recentStatement);

            await using (var db = await estate.Database.CreateContextAsync())
            {
                await db.Set<DocumentContentCacheEntryEntity>().ExecuteDeleteAsync();
                (await db.Set<DocumentVersionEntity>().SingleAsync(version => version.Id == filed)).CreatedAtUtc =
                    estate.Clock.GetUtcNow();
                await db.SaveChangesAsync();
            }
            Assert.Equal(filed, (await candidates.ListWordAsync(CancellationToken.None))!.VersionId);
            await using (var db = await estate.Database.CreateContextAsync())
            {
                db.Add(LiveThumbnail(estate, filed, CaseDocumentPreviews.RenditionVariant));
                await db.SaveChangesAsync();
            }
            Assert.Null(await candidates.ListWordAsync(CancellationToken.None));

            estate.Clock.Advance(WholeLook.Interval);
            Assert.Equal(older, (await candidates.ListWordAsync(CancellationToken.None))!.VersionId);
            Assert.Equal(older, (await candidates.ListWordAsync(CancellationToken.None))!.VersionId);
        }
    }

    /// <summary>
    /// The versions with no plain thumbnail come first, newest first, and two
    /// filed at the same moment in SQL Server's order of their identities;
    /// then a newer version that has its plain thumbnail and a saved rotation
    /// still to make. A deferred version gives its place to the next ones.
    /// </summary>
    [Fact]
    public async Task VersionsWithNoPlainThumbnailComeNewestFirstAheadOfASavedVariant()
    {
        var image = TransparentPng(width: 960, height: 480);
        var estate = await Estate.CreateDocumentAsync(image, "image/png");
        await using (estate)
        {
            var now = estate.Clock.GetUtcNow();
            var saved = estate.Request.VersionId!.Value;
            await using (var db = await estate.Database.CreateContextAsync())
            {
                (await db.Set<DocumentVersionEntity>().SingleAsync()).CreatedAtUtc = now.AddHours(-1);
                db.Add(LiveThumbnail(estate, saved, DocumentThumbnailCache.Variant));
                db.Add(new DocumentOccurrenceEntity
                {
                    Id = Guid.NewGuid(), CaseId = estate.Request.CaseId!.Value,
                    DocumentId = estate.Request.DocumentId!.Value, VersionId = saved,
                    Ordinal = 1, SourceOccurrenceIdentity = "saved-order", OperationKey = "saved-order",
                    SemanticRole = DocumentSemanticRole.Image, Source = DocumentSource.StaffUpload,
                    RecordedAtUtc = now.AddHours(-1), PreparedAtUtc = now.AddHours(-1),
                    RotationDegrees = 90
                });
                await db.SaveChangesAsync();
            }
            var newest = await AddImageVersionAsync(estate, 10, now.AddHours(-3), withPlainThumbnail: false);
            var sameMomentA = await AddImageVersionAsync(estate, 11, now.AddHours(-5), withPlainThumbnail: false);
            var sameMomentB = await AddImageVersionAsync(estate, 12, now.AddHours(-5), withPlainThumbnail: false);
            var oldest = await AddImageVersionAsync(estate, 13, now.AddDays(-2), withPlainThumbnail: false);
            var (first, second) = new SqlGuid(sameMomentA).CompareTo(new SqlGuid(sameMomentB)) < 0
                ? (sameMomentA, sameMomentB)
                : (sameMomentB, sameMomentA);
            await using var scope = estate.Database.CreateAsyncScope();
            var candidates = new EfDocumentThumbnailCandidates(
                scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
                estate.Clock);

            var listed = await candidates.ListAsync(10, CancellationToken.None);

            Assert.Equal([newest, first, second, oldest, saved], listed.Select(candidate => candidate.VersionId));
            Assert.Equal(
                [CaseAssetRotation.None, CaseAssetRotation.None, CaseAssetRotation.None,
                    CaseAssetRotation.None, CaseAssetRotation.Clockwise90],
                listed.Select(candidate => candidate.Rotation));
            Assert.Equal(
                [newest, first],
                (await candidates.ListAsync(2, CancellationToken.None)).Select(candidate => candidate.VersionId));

            candidates.Defer(newest);
            Assert.Equal(
                [first, second, oldest, saved],
                (await candidates.ListAsync(4, CancellationToken.None)).Select(candidate => candidate.VersionId));
        }
    }

    /// <summary>
    /// Adds a confirmed image version, in a document of its own, to the
    /// estate's Case, filed at the given time, with a live plain thumbnail when
    /// asked.
    /// </summary>
    private static async Task<Guid> AddImageVersionAsync(
        Estate estate, int ordinal, DateTimeOffset filedAtUtc, bool withPlainThumbnail)
    {
        var documentId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        await using var db = await estate.Database.CreateContextAsync();
        db.Add(new CaseDocumentEntity
        {
            Id = documentId, CaseId = estate.Request.CaseId!.Value, Ordinal = ordinal,
            SourceOccurrenceIdentity = $"thumbnail-candidate-{ordinal}"
        });
        db.Add(new DocumentVersionEntity
        {
            Id = versionId, DocumentId = documentId, Version = 1, FileName = $"photo-{ordinal}.png",
            MediaType = "image/png", ContentLength = estate.Request.ExpectedContentLength,
            Sha256 = estate.Request.ExpectedSha256, BoxFileId = $"box-file-{ordinal}",
            BoxVersionId = $"box-version-{ordinal}", CustodyStatus = DocumentCustodyStatus.Confirmed,
            CreatedAtUtc = filedAtUtc, CreatedBy = "test", IsCurrent = true
        });
        if (withPlainThumbnail)
        {
            db.Add(LiveThumbnail(estate, versionId, DocumentThumbnailCache.Variant));
        }
        await db.SaveChangesAsync();
        return versionId;
    }

    /// <summary>A thumbnail of the version under the given variant, live for a day from now.</summary>
    private static DocumentContentCacheEntryEntity LiveThumbnail(Estate estate, Guid versionId, string variant) => new()
    {
        Id = Guid.NewGuid(), DocumentVersionId = versionId, Variant = variant,
        BlobIdentity = $"made-{Guid.NewGuid():N}", VerifiedSha256 = estate.Request.ExpectedSha256,
        VerifiedSize = 64, ExpiresAtUtc = estate.Clock.GetUtcNow().AddHours(24),
        ConcurrencyToken = Guid.NewGuid()
    };

    /// <summary>
    /// The Worker's estimate sweep reads a filed PDF once, as the system
    /// worker, and records whether the import would read it: an Audatex
    /// estimate is one, an instruction letter is not. A version with an
    /// answer, a removed one and one still being stored are never listed.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheEstimateSweepRecordsEachFiledVersionOnce(bool isEstimate)
    {
        var content = isEstimate ? AudatexEstimateFixture.Build() : "%PDF-1.4 instruction letter"u8.ToArray();
        var estate = await Estate.CreateDocumentAsync(content, "application/pdf");
        await using (estate)
        {
            await using var scope = estate.Database.CreateAsyncScope();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            var source = new ImmediateSource(content);
            var sweep = new Pegasus.Core.Assessment.RecogniseFiledEstimates(
                new EfEstimateRecognitionCandidates(factory, estate.Clock),
                source,
                [new Pegasus.Infrastructure.Assessment.PdfEstimateDocumentParser()]);

            Assert.Equal(
                new Pegasus.Core.Assessment.RecogniseFiledEstimatesResult(
                    1, isEstimate ? 1 : 0, isEstimate ? 0 : 1, 0, null),
                await sweep.ExecuteAsync(5, CancellationToken.None));
            Assert.Equal(ActorKind.SystemWorker, Assert.Single(source.Actors).Kind);
            await using (var db = await estate.Database.CreateContextAsync())
            {
                var recorded = await db.Set<DocumentVersionEntity>().SingleAsync();
                Assert.Equal(isEstimate, recorded.IsRecognisedEstimate);
                // The format it was read in is kept with the answer.
                Assert.Equal(
                    isEstimate ? Pegasus.Core.Assessment.EstimateFormats.AudatexProvider : null,
                    recorded.RecognisedEstimateProvider);
            }
            Assert.Equal(0, (await sweep.ExecuteAsync(5, CancellationToken.None)).Candidates);

            foreach (var unlisted in new Action<DocumentVersionEntity>[]
            {
                version => version.IsLogicallyRemoved = true,
                version => version.CustodyStatus = DocumentCustodyStatus.Pending,
            })
            {
                await using (var db = await estate.Database.CreateContextAsync())
                {
                    var version = await db.Set<DocumentVersionEntity>().SingleAsync();
                    version.IsRecognisedEstimate = null;
                    version.IsLogicallyRemoved = false;
                    version.CustodyStatus = DocumentCustodyStatus.Confirmed;
                    unlisted(version);
                    await db.SaveChangesAsync();
                }
                Assert.Equal(0, (await sweep.ExecuteAsync(5, CancellationToken.None)).Candidates);
            }
        }
    }

    /// <summary>
    /// An estimate recognised before its format was kept is read once more
    /// by the same sweep for its format (operator, 6 October 2026), after
    /// every version never read, even an older one. A re-read that may pass
    /// records nothing and is read again later; one that definitely cannot
    /// determine the format records it as empty, so the version is not
    /// listed again. It stays an estimate either way.
    /// </summary>
    [Fact]
    public async Task TheEstimateSweepReadsARecognisedEstimateOnceMoreForItsFormat()
    {
        var content = AudatexEstimateFixture.Build();
        var estate = await Estate.CreateDocumentAsync(content, "application/pdf");
        await using (estate)
        {
            var recognised = estate.Request.VersionId!.Value;
            var unread = Guid.NewGuid();
            await using (var db = await estate.Database.CreateContextAsync())
            {
                var version = await db.Set<DocumentVersionEntity>().SingleAsync();
                version.IsRecognisedEstimate = true;
                var caseId = await db.Set<CaseDocumentEntity>()
                    .Where(document => document.Id == version.DocumentId)
                    .Select(document => document.CaseId)
                    .SingleAsync();
                var documentId = Guid.NewGuid();
                db.Add(new CaseDocumentEntity
                {
                    Id = documentId, CaseId = caseId, Ordinal = 2, SourceOccurrenceIdentity = "document-cache-unread"
                });
                db.Add(new DocumentVersionEntity
                {
                    Id = unread, DocumentId = documentId, Version = 1, FileName = version.FileName,
                    MediaType = version.MediaType, ContentLength = version.ContentLength, Sha256 = version.Sha256,
                    BoxFileId = "box-file-2", BoxVersionId = "box-version-2",
                    CustodyStatus = DocumentCustodyStatus.Confirmed,
                    CreatedAtUtc = version.CreatedAtUtc.AddDays(-1),
                    CreatedBy = "test", IsCurrent = true
                });
                await db.SaveChangesAsync();
            }
            await using var scope = estate.Database.CreateAsyncScope();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            var candidates = new EfEstimateRecognitionCandidates(factory, estate.Clock);

            // The older version never read comes first.
            var listed = await candidates.ListAsync(5, CancellationToken.None);
            Assert.Equal([unread, recognised], listed.Select(candidate => candidate.VersionId));
            Assert.Equal([false, true], listed.Select(candidate => candidate.IsRecognised));
            Assert.Equal(unread, Assert.Single(await candidates.ListAsync(1, CancellationToken.None)).VersionId);

            var sweep = new Pegasus.Core.Assessment.RecogniseFiledEstimates(
                candidates,
                new ImmediateSource(content),
                [new Pegasus.Infrastructure.Assessment.PdfEstimateDocumentParser()]);
            Assert.Equal(
                new Pegasus.Core.Assessment.RecogniseFiledEstimatesResult(2, 2, 0, 0, null),
                await sweep.ExecuteAsync(5, CancellationToken.None));
            await using (var db = await estate.Database.CreateContextAsync())
            {
                Assert.All(await db.Set<DocumentVersionEntity>().ToArrayAsync(), version =>
                {
                    Assert.True(version.IsRecognisedEstimate);
                    Assert.Equal(
                        Pegasus.Core.Assessment.EstimateFormats.AudatexProvider, version.RecognisedEstimateProvider);
                });
            }
            Assert.Equal(0, (await sweep.ExecuteAsync(5, CancellationToken.None)).Candidates);

            // A read that may pass records nothing: the version is deferred and
            // listed again once the deferral has passed.
            await using (var db = await estate.Database.CreateContextAsync())
            {
                var version = await db.Set<DocumentVersionEntity>().SingleAsync(item => item.Id == recognised);
                version.RecognisedEstimateProvider = null;
                await db.SaveChangesAsync();
            }
            var interrupted = new Pegasus.Core.Assessment.RecogniseFiledEstimates(
                candidates,
                new FailingSource(),
                [new Pegasus.Infrastructure.Assessment.PdfEstimateDocumentParser()]);
            Assert.Equal(
                new Pegasus.Core.Assessment.RecogniseFiledEstimatesResult(1, 0, 0, 1, nameof(IOException)),
                await interrupted.ExecuteAsync(5, CancellationToken.None));
            await using (var db = await estate.Database.CreateContextAsync())
            {
                var version = await db.Set<DocumentVersionEntity>().SingleAsync(item => item.Id == recognised);
                Assert.True(version.IsRecognisedEstimate);
                Assert.Null(version.RecognisedEstimateProvider);
            }
            Assert.Equal(0, (await interrupted.ExecuteAsync(5, CancellationToken.None)).Candidates);
            estate.Clock.Advance(TimeSpan.FromMinutes(11));

            // Bytes that are not the recorded version are permanently
            // unreadable: the format is recorded as not determined and
            // nothing else changes.
            var unreadable = new Pegasus.Core.Assessment.RecogniseFiledEstimates(
                candidates,
                new ImmediateSource("%PDF-1.4 instruction letter"u8.ToArray()),
                [new Pegasus.Infrastructure.Assessment.PdfEstimateDocumentParser()]);
            Assert.Equal(
                new Pegasus.Core.Assessment.RecogniseFiledEstimatesResult(
                    1, 0, 0, 1, nameof(Pegasus.Core.Assessment.EstimateParseRejectedException)),
                await unreadable.ExecuteAsync(5, CancellationToken.None));
            await using (var db = await estate.Database.CreateContextAsync())
            {
                var version = await db.Set<DocumentVersionEntity>().SingleAsync(item => item.Id == recognised);
                Assert.True(version.IsRecognisedEstimate);
                Assert.Equal(string.Empty, version.RecognisedEstimateProvider);
            }
            Assert.Equal(0, (await unreadable.ExecuteAsync(5, CancellationToken.None)).Candidates);
        }
    }

    private static BoxCustodyOptions BoxOptions() => BoxCustodyOptions.Create(
        "https://api.box.com/2.0/", "https://upload.box.com/api/2.0/", "405543781910",
        """{"boxAppSettings":{"clientID":"x","appAuth":{"publicKeyID":"x","privateKey":"x","passphrase":"x"}},"enterpriseID":"x"}""",
        "x", "holding");

    private static async Task<byte[]> ReadAsync(Stream stream)
    {
        using var output = new MemoryStream();
        await stream.CopyToAsync(output);
        return output.ToArray();
    }

    private static async Task<Measurement> MeasureReadAsync(
        CachedDocumentContentStore reader,
        ReadLogicalDocumentVersionRequest request,
        byte[] expected)
    {
        var allocatedBefore = GC.GetTotalAllocatedBytes(precise: false);
        var started = Stopwatch.GetTimestamp();
        await using var content = await reader.OpenAsync(request, default);
        Assert.Equal(expected, await ReadAsync(content.Content));
        return new(
            Stopwatch.GetElapsedTime(started),
            Math.Max(0, GC.GetTotalAllocatedBytes(precise: false) - allocatedBefore));
    }

    private void WriteMeasurements(string phase, Measurement[] values, long contentLength)
    {
        var elapsed = values.Select(value => value.Elapsed.TotalMilliseconds).Order().ToArray();
        var allocated = values.Select(value => value.AllocatedBytes).Order().ToArray();
        output.WriteLine(
            "cache-{0}: sample-count={1}; content-bytes={2}; elapsed-ms-p50={3:F3}; elapsed-ms-p95={4:F3}; process-allocated-bytes-p50={5}; process-allocated-bytes-p95={6}",
            phase,
            values.Length,
            contentLength,
            Percentile(elapsed, 0.50),
            Percentile(elapsed, 0.95),
            Percentile(allocated, 0.50),
            Percentile(allocated, 0.95));
    }

    private static T Percentile<T>(T[] sorted, double percentile) =>
        sorted[(int)Math.Ceiling(percentile * sorted.Length) - 1];

    private sealed record Measurement(TimeSpan Elapsed, long AllocatedBytes);

    private static byte[] JpegWithOrientation(int width, int height, ushort orientation)
    {
        using var bitmap = new SKBitmap(
            new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(bitmap))
        using (var paint = new SKPaint())
        {
            var halfWidth = width / 2f;
            var halfHeight = height / 2f;
            paint.Color = SKColors.Red;
            canvas.DrawRect(0, 0, halfWidth, halfHeight, paint);
            paint.Color = SKColors.Green;
            canvas.DrawRect(halfWidth, 0, width - halfWidth, halfHeight, paint);
            paint.Color = SKColors.Blue;
            canvas.DrawRect(0, halfHeight, halfWidth, height - halfHeight, paint);
            paint.Color = SKColors.Yellow;
            canvas.DrawRect(halfWidth, halfHeight, width - halfWidth, height - halfHeight, paint);
        }
        using var image = SKImage.FromBitmap(bitmap);
        using var jpeg = image.Encode(SKEncodedImageFormat.Jpeg, quality: 100);
        var encoded = jpeg.ToArray();
        byte[] exif =
        [
            0xff, 0xe1, 0x00, 0x22,
            (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0x00, 0x00,
            0x49, 0x49, 0x2a, 0x00, 0x08, 0x00, 0x00, 0x00,
            0x01, 0x00,
            0x12, 0x01, 0x03, 0x00, 0x01, 0x00, 0x00, 0x00,
            (byte)orientation, (byte)(orientation >> 8), 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00
        ];
        var oriented = new byte[encoded.Length + exif.Length];
        Buffer.BlockCopy(encoded, 0, oriented, 0, 2);
        Buffer.BlockCopy(exif, 0, oriented, 2, exif.Length);
        Buffer.BlockCopy(encoded, 2, oriented, exif.Length + 2, encoded.Length - 2);
        return oriented;
    }

    private static void AssertColorClose(SKColor actual, SKColor expected)
    {
        const int tolerance = 25;
        Assert.Equal(byte.MaxValue, actual.Alpha);
        Assert.InRange((int)actual.Red, Math.Max(0, expected.Red - tolerance), Math.Min(byte.MaxValue, expected.Red + tolerance));
        Assert.InRange((int)actual.Green, Math.Max(0, expected.Green - tolerance), Math.Min(byte.MaxValue, expected.Green + tolerance));
        Assert.InRange((int)actual.Blue, Math.Max(0, expected.Blue - tolerance), Math.Min(byte.MaxValue, expected.Blue + tolerance));
    }

    /// <summary>
    /// The plain thumbnail as it was rendered before the codec read the source stream in
    /// place: the source copied whole into native data, then decoded from that copy. The
    /// quality is the renderer's <c>JpegQuality</c>.
    /// </summary>
    private static byte[] ReferenceThumbnail(byte[] sourceBytes)
    {
        using var data = SKData.CreateCopy(sourceBytes);
        using var codec = SKCodec.Create(data);
        Assert.NotNull(codec);
        var origin = codec.EncodedOrigin;
        var transposed = EncodedImageOrientation.IsTransposed(origin);
        var displayedWidth = transposed ? codec.Info.Height : codec.Info.Width;
        var displayedHeight = transposed ? codec.Info.Width : codec.Info.Height;
        var scale = Math.Min(
            1d,
            (double)CaseDocumentThumbnails.LongestEdge / Math.Max(displayedWidth, displayedHeight));
        var targetWidth = Math.Max(1, (int)Math.Round(displayedWidth * scale));
        var targetHeight = Math.Max(1, (int)Math.Round(displayedHeight * scale));
        var decodedSize = codec.GetScaledDimensions((float)scale);
        using var decoded = SKBitmap.Decode(
            codec,
            new SKImageInfo(decodedSize.Width, decodedSize.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        Assert.NotNull(decoded);
        using var scaled = decoded.Resize(
            new SKImageInfo(
                transposed ? targetHeight : targetWidth,
                transposed ? targetWidth : targetHeight,
                SKColorType.Rgba8888,
                SKAlphaType.Premul),
            new SKSamplingOptions(SKFilterMode.Linear));
        Assert.NotNull(scaled);
        using var target = new SKBitmap(
            new SKImageInfo(targetWidth, targetHeight, SKColorType.Rgba8888, SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(target))
        {
            canvas.Clear(SKColors.White);
            EncodedImageOrientation.Apply(canvas, origin, targetWidth, targetHeight);
            canvas.DrawBitmap(scaled, 0, 0);
        }
        using var image = SKImage.FromBitmap(target);
        using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 78);
        return encoded.ToArray();
    }

    private static byte[] TransparentPng(int width, int height)
    {
        using var bitmap = new SKBitmap(
            new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        bitmap.Erase(SKColors.Transparent);
        using var image = SKImage.FromBitmap(bitmap);
        using var png = image.Encode(SKEncodedImageFormat.Png, quality: 100);
        return png.ToArray();
    }

    private sealed class Estate : IAsyncDisposable
    {
        private Estate(LocalDbTestDatabase database, CachedDocumentContentStore reader,
            CacheBlob blob, BoxHandler box, MutableTimeProvider clock,
            ReadLogicalDocumentVersionRequest request,
            IAsyncDisposable? readerScope = null)
        {
            Database = database; Reader = reader; Blob = blob; Box = box; Clock = clock;
            Request = request; this.readerScope = readerScope;
        }
        private readonly IAsyncDisposable? readerScope;
        public LocalDbTestDatabase Database { get; }
        public CachedDocumentContentStore Reader { get; }
        public CacheBlob Blob { get; }
        public BoxHandler Box { get; }
        public MutableTimeProvider Clock { get; }
        public ReadLogicalDocumentVersionRequest Request { get; }
        public Guid StaffId { get; private init; }

        public static async Task<Estate> CreateAsync(byte[] bytes)
        {
            var blob=new CacheBlob();
            var container=new CacheContainer(blob);
            var box=new BoxHandler(bytes);
            var options=BoxCustodyOptions.Create("https://api.box.com/2.0/","https://upload.box.com/api/2.0/",
                "405543781910","""{"boxAppSettings":{"clientID":"x","appAuth":{"publicKeyID":"x","privateKey":"x","passphrase":"x"}},"enterpriseID":"x"}""","x","holding");
            var clock=new MutableTimeProvider(new DateTimeOffset(2031,1,1,0,0,0,TimeSpan.Zero));
            var database = await LocalDbTestDatabase.CreateAsync(configureServices: services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);
                services.AddProductionDocumentStorage(_ => container, _ => false, _ => options);
                services.RemoveAll<IBoxAuthorizationHeaderProvider>();
                services.AddSingleton<IBoxAuthorizationHeaderProvider>(new Header());
                services.AddHttpClient(nameof(BoxContentClient))
                    .ConfigurePrimaryHttpMessageHandler(() => box);
            });
            var receiptId = Guid.NewGuid(); var assetId = Guid.NewGuid();
            var staffId = Guid.NewGuid();

            var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            await using (var db = await database.CreateContextAsync())
            {
                db.Add(new IntakeReceiptEntity
                {
                    Id=receiptId, SourceFileName="source.bin", MediaType="application/octet-stream",
                    SourceLength=bytes.Length, SourceHash=hash, SourceChannel="manual_upload",
                    ExternalReceiptToken=$"cache:{receiptId:N}", ReceivedAtUtc=DateTimeOffset.UtcNow,
                    ProcessedAtUtc=DateTimeOffset.UtcNow, SourceReaderKey="test", SourceReaderVersion="1",
                    Decision="unidentified", DecisionReason="Test.", EvidenceJson="[]", FieldsJson="[]",
                    OcrCandidatesJson="[]"
                });
                db.Add(new PegasusIdentityUser
                {
                    Id = staffId,
                    UserName = $"cache-{staffId:N}@example.invalid",
                    NormalizedUserName = $"CACHE-{staffId:N}@EXAMPLE.INVALID",
                    Email = $"cache-{staffId:N}@example.invalid",
                    NormalizedEmail = $"CACHE-{staffId:N}@EXAMPLE.INVALID",
                    IsEnabled = true,
                    SecurityStamp = Guid.NewGuid().ToString("N"),
                    ConcurrencyStamp = Guid.NewGuid().ToString("N")
                });
                var roleId = await db.Roles.Where(role => role.Name == StaffRoleNames.Engineer).Select(role => role.Id).SingleAsync();
                db.Add(new IdentityUserRole<Guid> { UserId = staffId, RoleId = roleId });
                db.Add(new IntakeAssetEntity
                {
                    Id=assetId, IntakeReceiptId=receiptId, SourceLabel="source", FileName="source.bin",
                    MediaType="application/octet-stream", Kind="source", Disposition="source",
                    ContentLength=bytes.Length, ContentHash=hash, StorageKey="staging",
                    BoxFileId="box-file-1", BoxVersionId="box-version-1", BoxParentFolderId="holding",
                    CustodyStatus="confirmed"
                });
                await db.SaveChangesAsync();
            }
            var scope = database.CreateAsyncScope();
            var logicalReader=scope.ServiceProvider.GetRequiredService<IReadLogicalDocumentVersion>();
            var reader=Assert.IsType<CachedDocumentContentStore>(logicalReader);
            Assert.Same(reader, scope.ServiceProvider.GetRequiredService<IDocumentContentCacheCleanup>());
            return new Estate(database,reader,blob,box,clock,
                new(ActionActor.Staff(staffId,[StaffRole.Engineer]),null,null,assetId,null,receiptId,hash,bytes.Length),
                scope)
                { StaffId = staffId };
        }

        public static async Task<Estate> CreateDocumentAsync(
            byte[] bytes,
            string mediaType = "application/octet-stream",
            ILogger<CachedDocumentContentStore>? logger = null)
        {
            var database = await LocalDbTestDatabase.CreateAsync();
            var staffId = Guid.NewGuid();

            var receiptId = Guid.NewGuid();
            var caseId = Guid.NewGuid();
            var documentId = Guid.NewGuid();
            var versionId = Guid.NewGuid();
            var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            await using (var db = await database.CreateContextAsync())
            {
                var principal = await SeededPrincipals.QdosAsync(db);
                db.Add(new PegasusIdentityUser
                {
                    Id = staffId,
                    UserName = $"cache-{staffId:N}@example.invalid",
                    NormalizedUserName = $"CACHE-{staffId:N}@EXAMPLE.INVALID",
                    IsEnabled = true,
                    SecurityStamp = Guid.NewGuid().ToString("N"),
                    ConcurrencyStamp = Guid.NewGuid().ToString("N")
                });
                var roleId = await db.Roles.Where(role => role.Name == StaffRoleNames.Engineer).Select(role => role.Id).SingleAsync();
                db.Add(new IdentityUserRole<Guid> { UserId = staffId, RoleId = roleId });
                db.Add(new IntakeReceiptEntity
                {
                    Id = receiptId, SourceFileName = "source.bin", MediaType = "application/octet-stream",
                    SourceLength = bytes.Length, SourceHash = hash, SourceChannel = "manual_upload",
                    ExternalReceiptToken = $"cache-document:{receiptId:N}", ReceivedAtUtc = DateTimeOffset.UtcNow,
                    ProcessedAtUtc = DateTimeOffset.UtcNow, SourceReaderKey = "test", SourceReaderVersion = "1",
                    Decision = "case_created", DecisionReason = "Test.", EvidenceJson = "[]", FieldsJson = "[]",
                    OcrCandidatesJson = "[]"
                });
                db.Add(new CaseEntity
                {
                    Id = caseId, PrincipalId = principal.Id, SequenceLineageId = principal.SequenceLineageId,
                    Year = 2031, Sequence = 91, Reference = "QDOS091", Type = "inspection",
                    InitialState = "NotReady", CustodyState = "confirmed", OriginIntakeReceiptId = receiptId,
                    CustodyRootRemoteId = "holding", CreatedAtUtc = DateTimeOffset.UtcNow,
                    ConcurrencyToken = Guid.NewGuid()
                });
                db.Add(new CaseDocumentEntity
                {
                    Id = documentId, CaseId = caseId, Ordinal = 1, SourceOccurrenceIdentity = "document-cache"
                });
                db.Add(new DocumentVersionEntity
                {
                    Id = versionId, DocumentId = documentId, Version = 1, FileName = "source.bin",
                    MediaType = mediaType, ContentLength = bytes.Length, Sha256 = hash,
                    BoxFileId = "box-file-1", BoxVersionId = "box-version-1",
                    CustodyStatus = DocumentCustodyStatus.Confirmed, CreatedAtUtc = DateTimeOffset.UtcNow,
                    CreatedBy = "test", IsCurrent = true
                });
                await db.SaveChangesAsync();
            }
            await using var scope = database.CreateAsyncScope();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            var blob = new CacheBlob();
            var box = new BoxHandler(bytes);
            var options = BoxCustodyOptions.Create(
                "https://api.box.com/2.0/", "https://upload.box.com/api/2.0/", "405543781910",
                """{"boxAppSettings":{"clientID":"x","appAuth":{"publicKeyID":"x","privateKey":"x","passphrase":"x"}},"enterpriseID":"x"}""",
                "x", "holding");
            var clock = new MutableTimeProvider(new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var reader = new CachedDocumentContentStore(
                factory, new CacheContainer(blob), new BoxContentClient(options, new HttpClient(box), new Header(), clock, TimeProviderMemoryCache.Create(clock)), clock,
                logger: logger);
            return new Estate(database, reader, blob, box, clock,
                new(ActionActor.Staff(staffId, [StaffRole.Engineer]), documentId, versionId, null,
                    caseId, null, hash, bytes.Length))
                { StaffId = staffId };
        }
        /// <summary>
        /// A store over this estate's database, cache blob and Box, as a new work
        /// item would have: its own publisher, with the given bound on a publish
        /// (the production bound when none is given).
        /// </summary>
        public async Task<CachedDocumentContentStore> PublisherAsync(
            ILogger<CachedDocumentContentStore>? logger, TimeSpan? filingPublishTimeout = null)
        {
            await using var scope = Database.CreateAsyncScope();
            return new CachedDocumentContentStore(
                scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
                new CacheContainer(Blob),
                new BoxContentClient(BoxOptions(), new HttpClient(Box), new Header(), Clock, TimeProviderMemoryCache.Create(Clock)),
                Clock,
                logger: logger,
                filingPublishTimeout: filingPublishTimeout);
        }

        /// <summary>
        /// A store over this estate's database, cache blob and Box that can read
        /// the copies intake retained.
        /// </summary>
        public async Task<CachedDocumentContentStore> RetainedCopyPublisherAsync(
            IIntakeArtifactStore retained, ILogger<CachedDocumentContentStore>? logger = null)
        {
            await using var scope = Database.CreateAsyncScope();
            return new CachedDocumentContentStore(
                scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
                new CacheContainer(Blob),
                new BoxContentClient(BoxOptions(), new HttpClient(Box), new Header(), Clock, TimeProviderMemoryCache.Create(Clock)),
                Clock,
                logger: logger,
                intakeArtifacts: retained);
        }

        public async ValueTask DisposeAsync()
        {
            if (readerScope is not null) await readerScope.DisposeAsync();
            await Database.DisposeAsync();
        }
    }

    /// <summary>The copies intake retained, by storage key.</summary>
    private sealed class RetainedCopies(Dictionary<string, byte[]> copies) : IIntakeArtifactStore
    {
        public Task<string> StoreAsync(
            string contentHash, ReadOnlyMemory<byte> content, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<StagedArtifactInventoryItem> StageAsync(
            Guid stagedReceiptId, string contentHash, Stream content, long contentLength,
            DateTimeOffset firstSeenAtUtc, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ReadOnlyMemory<byte>?> ReadByHashAsync(string contentHash, CancellationToken cancellationToken) =>
            Task.FromResult<ReadOnlyMemory<byte>?>(null);

        public Task<ReadOnlyMemory<byte>?> ReadAsync(string storageKey, CancellationToken cancellationToken) =>
            Task.FromResult(copies.TryGetValue(storageKey, out var bytes) ? (ReadOnlyMemory<byte>?)bytes : null);
    }

    private sealed class GatedThumbnailSource(byte[] content) : IReadLogicalDocumentVersion
    {
        private readonly TaskCompletionSource firstRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int reads;

        public Task FirstRead => firstRead.Task;

        public int Reads => Volatile.Read(ref reads);

        public void Release() => release.TrySetResult();

        public async Task<LogicalDocumentContent> OpenAsync(
            ReadLogicalDocumentVersionRequest request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref reads);
            firstRead.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
            return new LogicalDocumentContent(
                new MemoryStream(content, writable: false),
                request.DocumentId,
                request.VersionId,
                request.IntakeAssetId,
                request.ExpectedSha256,
                request.ExpectedContentLength,
                "source.png",
                "image/png");
        }
    }

    /// <summary>The verified full bytes, answered at once, with who asked.</summary>
    /// <summary>A custody read that fails in a way that may pass.</summary>
    private sealed class FailingSource : IReadLogicalDocumentVersion
    {
        public Task<LogicalDocumentContent> OpenAsync(
            ReadLogicalDocumentVersionRequest request,
            CancellationToken cancellationToken) =>
            throw new IOException("Box said later.");
    }

    private sealed class ImmediateSource(byte[] content) : IReadLogicalDocumentVersion
    {
        public List<ActionActor> Actors { get; } = [];

        public Task<LogicalDocumentContent> OpenAsync(
            ReadLogicalDocumentVersionRequest request,
            CancellationToken cancellationToken)
        {
            Actors.Add(request.Actor);
            return Task.FromResult(new LogicalDocumentContent(
                new MemoryStream(content, writable: false),
                request.DocumentId,
                request.VersionId,
                request.IntakeAssetId,
                request.ExpectedSha256,
                content.LongLength,
                "source.png",
                "image/png"));
        }
    }

    /// <summary>
    /// Runs the callback it is armed with once, just before the first UPDATE a
    /// context sends, so a test can change a row between a pass's read and its
    /// claim.
    /// </summary>
    private sealed class BeforeFirstUpdateInterceptor : DbCommandInterceptor
    {
        private Func<Task>? callback;

        public void Arm(Func<Task> value) => Volatile.Write(ref callback, value);

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("UPDATE", StringComparison.Ordinal)
                && Interlocked.Exchange(ref callback, null) is { } once)
            {
                await once();
            }
            return result;
        }
    }

    private sealed class CancellingReadStream(byte[] content, CancellationTokenSource cancellation)
        : MemoryStream(content, writable: false)
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            cancellation.Cancel();
            return base.Read(buffer, offset, count);
        }
    }

    private sealed class CacheContainer(CacheBlob blob) : BlobContainerClient
    {
        public override BlobClient GetBlobClient(string blobName) { blob.BlobName=blobName; return blob; }
    }

    /// <summary>A container that keeps one blob for each name it is asked for.</summary>
    private sealed class NamedCacheContainer : BlobContainerClient
    {
        private readonly Dictionary<string, CacheBlob> blobs = [];

        public int UploadCount
        {
            get { lock (blobs) { return blobs.Values.Sum(blob => blob.UploadCount); } }
        }

        /// <summary>Every blob asked for so far.</summary>
        public IReadOnlyList<CacheBlob> Blobs
        {
            get { lock (blobs) { return [.. blobs.Values]; } }
        }

        /// <summary>The blob a version's original is cached under.</summary>
        public CacheBlob BlobOf(Guid versionId)
        {
            lock (blobs)
            {
                return blobs.Values.Single(blob => blob.BlobName.EndsWith(versionId.ToString("D"), StringComparison.Ordinal));
            }
        }

        public override BlobClient GetBlobClient(string blobName)
        {
            lock (blobs)
            {
                if (!blobs.TryGetValue(blobName, out var blob))
                {
                    blob = new CacheBlob { BlobName = blobName };
                    blobs[blobName] = blob;
                }
                return blob;
            }
        }
    }

    private sealed class RecordingLogger : ILogger<CachedDocumentContentStore>
    {
        private readonly Lock guard = new();
        private readonly List<LogLevel> levels = [];

        public IReadOnlyList<LogLevel> Levels
        {
            get
            {
                lock (guard)
                {
                    return [.. levels];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (guard)
            {
                levels.Add(logLevel);
            }
        }
    }

    private sealed class CacheBlob : BlobClient
    {
        private ETag etag = new("\"1\"");
        public string BlobName { get; set; }="";
        public byte[]? Content { get; set; }
        private int deleteCount;
        public int DeleteCount => Volatile.Read(ref deleteCount);
        /// <summary>Awaited by every delete before it answers, so a test can hold it or change SQL during it.</summary>
        public Func<Task>? OnDelete { get; set; }
        /// <summary>Answers every delete with this status instead of deleting.</summary>
        public int? DeleteFailureStatus { get; set; }
        public int UploadCount { get; private set; }
        /// <summary>Awaited by every upload before it is taken, so a test can hold the write.</summary>
        public Func<Task>? OnUpload { get; set; }
        private int propertiesReads;
        /// <summary>Property reads (HEAD requests) asked for.</summary>
        public int PropertiesReads => Volatile.Read(ref propertiesReads);
        public bool DeleteResult { get; set; } = true;
        public bool MissingContentIsNotFound { get; set; }
        public bool DeletePreconditionFails { get; set; }
        /// <summary>Answers every upload with the store being unavailable.</summary>
        public bool FailUploads { get; set; }
        /// <summary>
        /// Never answers an upload, and ignores the token it is given: a storage
        /// call that hangs and cannot be told to stop.
        /// </summary>
        public bool HangUploads { get; set; }
        private int uploadAttempts;
        /// <summary>Uploads asked for, whether they hung, failed or wrote.</summary>
        public int UploadAttempts => Volatile.Read(ref uploadAttempts);
        public void ReplaceContent(byte[] content) { Content = content; etag = new ETag("\"2\""); }
        public override string Name=>BlobName;
        public override async Task<Response<BlobContentInfo>> UploadAsync(Stream content,BlobUploadOptions options,CancellationToken token=default)
        {
            if (OnUpload is { } hook)
            {
                await hook();
            }
            return await UploadNowAsync(content);
        }
        private Task<Response<BlobContentInfo>> UploadNowAsync(Stream content)
        {
            Interlocked.Increment(ref uploadAttempts);
            if (HangUploads)
            {
                return new TaskCompletionSource<Response<BlobContentInfo>>().Task;
            }
            if (FailUploads)
            {
                return Task.FromException<Response<BlobContentInfo>>(
                    new RequestFailedException(503, "The blob store is unavailable."));
            }
            lock (this)
            {
                if (Content is not null)
                {
                    // What Azure answers an If-None-Match: * upload that lost the race.
                    return Task.FromException<Response<BlobContentInfo>>(
                        new RequestFailedException(409, "The specified blob already exists.", "BlobAlreadyExists", null));
                }
                using var m=new MemoryStream();
                content.CopyTo(m);
                Content=m.ToArray();
                UploadCount++;
                return Task.FromResult(Response.FromValue(
                    BlobsModelFactory.BlobContentInfo(etag,DateTimeOffset.UtcNow,null,null,0),
                    new StubResponse()));
            }
        }
        public override Task<Response<BlobProperties>> GetPropertiesAsync(BlobRequestConditions? conditions=null,CancellationToken token=default)
        {
            Interlocked.Increment(ref propertiesReads);
            if (Content is null && MissingContentIsNotFound)
            {
                return Task.FromException<Response<BlobProperties>>(new RequestFailedException(404, "missing"));
            }
            if (conditions?.IfMatch is { } expected && expected != etag)
            {
                return Task.FromException<Response<BlobProperties>>(new RequestFailedException(412, "condition"));
            }
            return Task.FromResult(Response.FromValue(BlobsModelFactory.BlobProperties(contentLength:Content?.LongLength??0,eTag:etag,metadata:new Dictionary<string,string>{{"sha256",Convert.ToHexString(SHA256.HashData(Content??[])).ToLowerInvariant()}}),new StubResponse()));
        }
        private readonly List<(long Offset, long? Length, ETag? IfMatch)> downloads = [];
        /// <summary>Every download asked for: the range it started at and the ETag it was pinned to.</summary>
        public (long Offset, long? Length, ETag? IfMatch)[] Downloads
        {
            get { lock (downloads) { return downloads.ToArray(); } }
        }
        public override Task<Response<BlobDownloadStreamingResult>> DownloadStreamingAsync(BlobDownloadOptions? options=null,CancellationToken token=default)
        {
            var range = options?.Range ?? default;
            lock (downloads)
            {
                downloads.Add((range.Offset, range.Length, options?.Conditions?.IfMatch));
            }
            if (Content is null && MissingContentIsNotFound)
            {
                return Task.FromException<Response<BlobDownloadStreamingResult>>(
                    new RequestFailedException(404, "missing"));
            }
            var content = Content ?? [];
            var start = (int)Math.Min(range.Offset, content.Length);
            var end = range.Length is { } length ? (int)Math.Min(content.Length, start + length) : content.Length;
            return Task.FromResult(Response.FromValue(
                BlobsModelFactory.BlobDownloadStreamingResult(new MemoryStream(content[start..end])),
                new StubResponse()));
        }
        public override async Task<Response<bool>> DeleteIfExistsAsync(DeleteSnapshotsOption option=default,BlobRequestConditions? conditions=null,CancellationToken token=default)
        {
            Interlocked.Increment(ref deleteCount);
            if (OnDelete is { } hook)
            {
                await hook();
            }
            if (DeleteFailureStatus is { } status)
            {
                throw new RequestFailedException(status, "failure");
            }
            if (DeletePreconditionFails || (conditions?.IfMatch is { } expected && expected != etag))
            {
                throw new RequestFailedException(412, "condition");
            }
            Content=null;
            return Response.FromValue(DeleteResult,new StubResponse());
        }
    }
    private sealed class BoxHandler(byte[] bytes) : HttpMessageHandler
    {
        private byte[] served = bytes;
        /// <summary>Serves these bytes from now on, whatever custody recorded.</summary>
        public void Serve(byte[] other) => served = other;
        public int Downloads { get; private set; } public string? RequestedVersion { get; private set; } public bool Unavailable { get; set; }
        /// <summary>Box answers 404 for the version's content, and the file's own metadata as before.</summary>
        public bool ContentMissing { get; set; }
        /// <summary>Box answers 404 for the file itself.</summary>
        public bool FileMissing { get; set; }
        /// <summary>The folder Box reports as the file's parent: the holding folder unless a test files it elsewhere.</summary>
        public string FileParent { get; set; } = "holding";
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            var path=request.RequestUri!.AbsolutePath;
            if(path.EndsWith("/content",StringComparison.Ordinal) && ContentMissing) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            if(path.Contains("/files/",StringComparison.Ordinal) && FileMissing) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            if(path.EndsWith("/content",StringComparison.Ordinal)){ Downloads++; RequestedVersion=System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["version"]; if(Unavailable)return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)); return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(served)}); }
            var body=path.Contains("/files/",StringComparison.Ordinal)
                ? $$$"""{"id":"box-file-1","type":"file","parent":{"id":"{{{FileParent}}}"}}"""
                : path.Contains($"/folders/{FileParent}",StringComparison.Ordinal)
                    ? $$$"""{"id":"{{{FileParent}}}","type":"folder","parent":{"id":"405543781910"}}"""
                    : """{"id":"405543781910","type":"folder"}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(body,Encoding.UTF8,"application/json")});
        }
    }
    private sealed class Header : IBoxAuthorizationHeaderProvider { public Task<string> GetAuthorizationHeaderAsync(CancellationToken token)=>Task.FromResult("Bearer x"); public Task<bool> RenewIfDueAsync(CancellationToken token)=>Task.FromResult(false); }
    private sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow()=>now; public void Advance(TimeSpan value)=>now=now.Add(value); }
    private sealed class StubResponse : Response
    {
        public override int Status=>200; public override string ReasonPhrase=>"OK"; public override Stream? ContentStream{get;set;} public override string ClientRequestId{get;set;}="";
        public override void Dispose(){} protected override bool ContainsHeader(string name)=>false; protected override IEnumerable<HttpHeader> EnumerateHeaders()=>[]; protected override bool TryGetHeader(string name,out string value){value="";return false;} protected override bool TryGetHeaderValues(string name,out IEnumerable<string> values){values=[];return false;}
    }
}
