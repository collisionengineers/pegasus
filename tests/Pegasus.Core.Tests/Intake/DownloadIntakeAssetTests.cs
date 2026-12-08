using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Documents;

namespace Pegasus.Core.Tests.Intake;

public sealed class DownloadIntakeAssetTests
{
    [Fact]
    public async Task AnAssetOverTheCallersLengthBoundIsRefusedBeforeReadingItsBytes()
    {
        var receiptId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var asset = new IntakeAssetRecord(
            assetId,
            "asset",
            "large.bin",
            "application/octet-stream",
            IntakeAssetKind.Attachment,
            IntakeAssetDisposition.Source,
            DocumentUploadLimits.MaximumContentBytes + 1L,
            "ABC",
            "asset-key",
            null,
            null,
            null,
            null);
        var artifacts = new RecordingArtifacts();
        var download = new DownloadIntakeAsset(new ReceiptQueries(receiptId, asset), artifacts);

        var refusal = await Assert.ThrowsAsync<InvalidDataException>(() => download.ExecuteAsync(
            new(
                receiptId,
                assetId,
                ActionActor.Automation("mcp-test"),
                MaximumContentLength: DocumentUploadLimits.MaximumContentBytes)));

        Assert.Contains(
            $"maximum content size of {DocumentUploadLimits.MaximumContentBytes} bytes",
            refusal.Message,
            StringComparison.Ordinal);
        Assert.Equal(0, artifacts.Reads);
    }

    private sealed class ReceiptQueries(Guid expectedReceiptId, IntakeAssetRecord asset) : IIntakeReceiptQueries
    {
        public Task<IntakeReceipt?> GetAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult<IntakeReceipt?>(null);

        public Task<IntakeAssetRecord?> GetAssetAsync(
            Guid receiptId,
            Guid assetId,
            CancellationToken cancellationToken) =>
            Task.FromResult<IntakeAssetRecord?>(
                receiptId == expectedReceiptId && assetId == asset.Id ? asset : null);
    }

    private sealed class RecordingArtifacts : IIntakeArtifactStore
    {
        public int Reads { get; private set; }

        public Task<string> StoreAsync(
            string contentHash,
            ReadOnlyMemory<byte> content,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<StagedArtifactInventoryItem> StageAsync(
            Guid stagedReceiptId,
            string contentHash,
            Stream content,
            long contentLength,
            DateTimeOffset firstSeenAtUtc,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ReadOnlyMemory<byte>?> ReadAsync(string storageKey, CancellationToken cancellationToken)
        {
            Reads++;
            return Task.FromResult<ReadOnlyMemory<byte>?>(null);
        }

        public Task<ReadOnlyMemory<byte>?> ReadByHashAsync(string contentHash, CancellationToken cancellationToken) =>
            Task.FromResult<ReadOnlyMemory<byte>?>(null);
    }
}
