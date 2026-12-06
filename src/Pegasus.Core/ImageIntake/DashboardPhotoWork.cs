using Pegasus.Core.Intake;

namespace Pegasus.Core.ImageIntake;

public sealed record DashboardPhotoClaim(Guid WorkItemId, Guid CaseId, Guid ReceiptId, Guid AssetId, string LeaseToken, int AttemptCount);

/// <summary>Stores one durable external work item and processing lease per picture and Case.</summary>
public interface IDashboardPhotoWorkStore
{
    Task<DashboardPhotoClaim?> ClaimAsync(Guid workItemId, DateTimeOffset now, TimeSpan lease,
        CancellationToken cancellationToken);
    Task CompleteAsync(DashboardPhotoClaim claim, string outcome, DateTimeOffset now, CancellationToken cancellationToken);
    Task RetryAsync(DashboardPhotoClaim claim, DateTimeOffset dueAt, bool returnAttempt, CancellationToken cancellationToken);
    Task CompleteFailureAsync(DashboardPhotoClaim claim, DashboardDeclineReason reason, string detail,
        DateTimeOffset now, CancellationToken cancellationToken);
}

public interface IProcessDashboardPhoto
{
    Task ExecuteAsync(Guid workItemId, CancellationToken cancellationToken);
}

/// <summary>Processes one photograph under its own durable work lease.</summary>
public sealed class ProcessDashboardPhoto(
    DashboardReaderGate gate, IDashboardPhotoWorkStore store, IIntakeReceiptQueries receipts,
    DashboardPhotoReader reader, TimeProvider clock) : IProcessDashboardPhoto
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(2);

    public async Task ExecuteAsync(Guid workItemId, CancellationToken cancellationToken)
    {
        var claim = await store.ClaimAsync(workItemId, clock.GetUtcNow(), Lease, cancellationToken);
        if (claim is null) return;
        try
        {
            if (!gate.Enabled)
            {
                await store.CompleteAsync(claim, "reader_off", clock.GetUtcNow(), cancellationToken);
                return;
            }
            var receipt = await receipts.GetAsync(claim.ReceiptId, cancellationToken);
            var asset = receipt?.AssetRecords.FirstOrDefault(item => item.Id == claim.AssetId);
            if (receipt?.CurrentCaseId != claim.CaseId || asset is null || !InstructionEvidenceImages.IsImage(asset.MediaType))
            {
                await store.CompleteAsync(claim, "association_changed", clock.GetUtcNow(), cancellationToken);
                return;
            }
            await reader.ReadAsync(receipt, asset, cancellationToken);
            await store.CompleteAsync(claim, "recorded", clock.GetUtcNow(), cancellationToken);
        }
        catch (DashboardReaderBusyException) when (!cancellationToken.IsCancellationRequested)
        {
            await store.RetryAsync(claim, clock.GetUtcNow() + RetryDelay, true, cancellationToken);
        }
        catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception) && !cancellationToken.IsCancellationRequested)
        {
            if (claim.AttemptCount >= IntakeOcrPolicy.MaximumAttempts)
                await store.CompleteFailureAsync(claim, DashboardDeclineReason.RecognitionFailure,
                    exception.GetType().Name, clock.GetUtcNow(), cancellationToken);
            else
                await store.RetryAsync(claim, clock.GetUtcNow() + RetryDelay, false, cancellationToken);
        }
    }
}
