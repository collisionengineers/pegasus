using System.Security.Cryptography;
using Pegasus.Core.Intake;

namespace Pegasus.Core.ImageIntake;

/// <summary>Uses the existing feature-gate convention; the reader is off by default.</summary>
public sealed record DashboardReaderGate(bool Enabled = false);

public interface IDashboardOcrEngine
{
    IReadOnlyList<DashboardTextLine> Recognize(ReadOnlyMemory<byte> imageBytes, CancellationToken cancellationToken);
}

/// <summary>A permanent failure or time limit for one image, not a retryable dependency failure.</summary>
public sealed class DashboardImageException(DashboardDeclineReason reason) : Exception
{
    public DashboardDeclineReason Reason { get; } = reason;
}

public sealed class DashboardReaderBusyException() : Exception("The dashboard reader is busy.");

public interface IDashboardPhotoLabelLookup
{
    Task<bool> IsDashboardCaptureAsync(IntakeReceipt receipt, Guid assetId, CancellationToken cancellationToken);
    Task<string?> FindPrincipalCodeAsync(IntakeReceipt receipt, CancellationToken cancellationToken);
}

/// <summary>Read and retain an asset-scoped result; the ladder decides whether it can fill.</summary>
public sealed class DashboardPhotoReader(
    DashboardReaderGate gate,
    IDashboardOcrEngine engine,
    IDashboardMileageReadingStore store,
    IDashboardPhotoLabelLookup labels,
    IIntakeArtifactStore artifacts,
    IDashboardMileageCandidateSink? candidateSink = null)
{
    public async Task ReadAsync(IntakeReceipt receipt, IntakeAssetRecord asset, CancellationToken cancellationToken)
    {
        if (!gate.Enabled) return;
        var prior = await store.FindByAssetAsync(asset.Id, cancellationToken);
        if (prior is not null && string.Equals(prior.ContentHash, asset.ContentHash, StringComparison.OrdinalIgnoreCase))
        {
            if (candidateSink is not null) await candidateSink.OfferAsync(receipt, prior, cancellationToken);
            return;
        }
        var principal = await labels.FindPrincipalCodeAsync(receipt, cancellationToken);
        var labelled = await labels.IsDashboardCaptureAsync(receipt, asset.Id, cancellationToken)
            || DashboardPhotoLabels.IsDashboard(null, principal, asset.FileName);
        DashboardMileageParseResult result;
        try
        {
            var bytes = await artifacts.ReadAsync(asset.StorageKey, cancellationToken);
            if (bytes is null) result = new(null, DashboardDeclineReason.ArtifactMissing);
            else if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes.Value.Span)), asset.ContentHash, StringComparison.OrdinalIgnoreCase))
                result = new(null, DashboardDeclineReason.ArtifactIntegrityFailure);
            else result = DashboardMileageParser.Parse(engine.Recognize(bytes.Value, cancellationToken));
        }
        catch (DashboardImageException exception)
        {
            result = new(null, exception.Reason);
        }
        catch (OutOfMemoryException)
        {
            result = new(null, DashboardDeclineReason.RecognitionFailure);
        }

        var reading = new DashboardMileageReading(receipt.Id, asset.Id, asset.ContentHash, labelled,
            result.Read?.Figure, result.Read?.Unit ?? DashboardMileageUnit.Unknown, result.Read?.Line.Confidence,
            result.DeclineReason, DashboardMileageReading.CurrentEngineVersion, DashboardMileageReading.KeyFor(receipt.Id, asset.Id));
        var recorded = await store.RecordAsync(reading, cancellationToken);
        if (candidateSink is not null) await candidateSink.OfferAsync(receipt, recorded, cancellationToken);
    }
}
