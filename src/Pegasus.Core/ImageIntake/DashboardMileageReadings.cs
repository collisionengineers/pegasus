using Pegasus.Core.Intake;

namespace Pegasus.Core.ImageIntake;

/// <summary>A per-picture observation, not an authority to fill a Case.</summary>
public sealed record DashboardMileageReading(
    Guid IntakeReceiptId,
    Guid IntakeAssetId,
    string ContentHash,
    bool LabelledDashboard,
    int? Figure,
    DashboardMileageUnit Unit,
    double? Confidence,
    DashboardDeclineReason? DeclineReason,
    string EngineVersion,
    string OperationKey);

public interface IDashboardMileageReadingStore
{
    Task<DashboardMileageReading> RecordAsync(DashboardMileageReading reading, CancellationToken cancellationToken);
    Task<DashboardMileageReading?> FindByAssetAsync(Guid intakeAssetId, CancellationToken cancellationToken);
}

/// <summary>Offers a retained photo result to its associated work's mileage ladder.</summary>
public interface IDashboardMileageCandidateSink
{
    Task OfferAsync(IntakeReceipt receipt, DashboardMileageReading reading, CancellationToken cancellationToken);
}

/// <summary>The ladder can read a stored per-picture result without initiating recognition.</summary>
public sealed class GetDashboardMileageReading(IDashboardMileageReadingStore store)
{
    public Task<DashboardMileageReading?> ExecuteAsync(Guid intakeAssetId, CancellationToken cancellationToken) =>
        store.FindByAssetAsync(intakeAssetId, cancellationToken);
}
