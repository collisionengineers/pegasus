using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Custody;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.PhotoCapture;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>Uses the existing external-work outbox, with one lease per picture.</summary>
internal sealed class EfDashboardPhotoWorkStore(IDbContextFactory<PegasusDbContext> factory) : IDashboardPhotoWorkStore
{
    internal static async Task EnqueueForReceiptAsync(PegasusDbContext db, DashboardReaderGate? gate,
        Guid caseId, Guid receiptId, string eventKey, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (gate is not { Enabled: true }) return;
        var assets = await db.IntakeAssets.AsNoTracking().Where(item => item.IntakeReceiptId == receiptId
                && (item.MediaType == "image/jpeg" || item.MediaType == "image/png"))
            .OrderBy(item => item.Id).Select(item => item.Id).ToListAsync(cancellationToken);
        foreach (var assetId in assets)
        {
            var key = Key(caseId, assetId, eventKey);
            await db.Database.ExecuteSqlAsync(
                $"SELECT 1 FROM [ExternalWorkItems] WITH (UPDLOCK, HOLDLOCK) WHERE [OperationKey] = {key}", cancellationToken);
            if (db.ExternalWorkItems.Local.Any(item => item.OperationKey == key)
                || await db.ExternalWorkItems.AnyAsync(item => item.OperationKey == key, cancellationToken)) continue;
            db.ExternalWorkItems.Add(new ExternalWorkItemEntity
            {
                Id = Guid.NewGuid(), CaseId = caseId, Kind = ExternalWorkKinds.DashboardPhoto, OperationKey = key,
                State = ExternalWorkStatePersistence.Pending, DueAtUtc = now
            });
        }
    }

    public async Task<DashboardPhotoClaim?> ClaimAsync(Guid workItemId, DateTimeOffset now, TimeSpan lease,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var row = await db.ExternalWorkItems.AsNoTracking().SingleOrDefaultAsync(item => item.Id == workItemId, cancellationToken)
            ?? throw new InvalidOperationException("The photo work item is unavailable.");
        if (row.Kind != ExternalWorkKinds.DashboardPhoto || row.CaseId is null || !TryParseKey(row.OperationKey, out var caseId, out var assetId)
            || row.CaseId != caseId) throw new InvalidDataException("The photo work item is invalid.");
        if (row.State is ExternalWorkStatePersistence.Completed or ExternalWorkStatePersistence.Failed) return null;
        if (row.State == ExternalWorkStatePersistence.Pending && row.DueAtUtc > now) return null;
        if (row.State == ExternalWorkStatePersistence.Processing && row.LeaseExpiresAtUtc > now)
            throw new IntakeDependencyUnavailableException("The photo work item is already leased.");
        if (row.State is not (ExternalWorkStatePersistence.Pending or ExternalWorkStatePersistence.Dispatching
            or ExternalWorkStatePersistence.Queued or ExternalWorkStatePersistence.Processing))
            throw new InvalidDataException("The photo work item has an unknown state.");
        var token = Guid.NewGuid().ToString("N");
        var updated = await db.ExternalWorkItems.Where(item => item.Id == row.Id && item.State == row.State
                && item.AttemptCount == row.AttemptCount && item.LeaseToken == row.LeaseToken && item.LeaseExpiresAtUtc == row.LeaseExpiresAtUtc)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.State, ExternalWorkStatePersistence.Processing)
                .SetProperty(item => item.AttemptCount, item => item.AttemptCount + 1)
                .SetProperty(item => item.LeaseToken, token).SetProperty(item => item.LeaseExpiresAtUtc, now + lease), cancellationToken);
        if (updated != 1) throw new IntakeDependencyUnavailableException("The photo work item was claimed elsewhere.");
        var receiptId = await db.IntakeAssets.AsNoTracking().Where(item => item.Id == assetId)
            .Select(item => (Guid?)item.IntakeReceiptId).SingleOrDefaultAsync(cancellationToken) ?? Guid.Empty;
        return new(row.Id, caseId, receiptId, assetId, token, row.AttemptCount + 1);
    }

    public Task CompleteAsync(DashboardPhotoClaim claim, string outcome, DateTimeOffset now, CancellationToken cancellationToken) =>
        UpdateAsync(claim, ExternalWorkStatePersistence.Completed, now, outcome, false, cancellationToken);

    public Task RetryAsync(DashboardPhotoClaim claim, DateTimeOffset dueAt, bool returnAttempt, CancellationToken cancellationToken) =>
        UpdateAsync(claim, ExternalWorkStatePersistence.Pending, dueAt, null, returnAttempt, cancellationToken);

    public async Task CompleteFailureAsync(DashboardPhotoClaim claim, DashboardDeclineReason reason, string detail,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginReadCommittedAsync(cancellationToken);
        var updated = await db.ExternalWorkItems.Where(item => item.Id == claim.WorkItemId
                && item.State == ExternalWorkStatePersistence.Processing && item.LeaseToken == claim.LeaseToken)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.State, ExternalWorkStatePersistence.Completed)
                .SetProperty(item => item.DueAtUtc, now).SetProperty(item => item.CompletedAtUtc, now)
                .SetProperty(item => item.LeaseToken, (string?)null).SetProperty(item => item.LeaseExpiresAtUtc, (DateTimeOffset?)null)
                .SetProperty(item => item.ExternalReceipt, detail).SetProperty(item => item.FailureCode, (string?)null)
                .SetProperty(item => item.FailureReason, (string?)null), cancellationToken);
        if (updated != 1) throw new IntakeDependencyUnavailableException("The photo work lease was lost.");
        await RecordFailureAsync(db, claim.CaseId, claim.AssetId, reason, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    internal static async Task RecordFailureAsync(PegasusDbContext db, Guid caseId, Guid assetId,
        DashboardDeclineReason reason, CancellationToken cancellationToken)
    {
        var asset = await db.IntakeAssets.AsNoTracking().Include(item => item.IntakeReceipt)
            .SingleOrDefaultAsync(item => item.Id == assetId, cancellationToken);
        if (asset is null) return;
        var receipt = asset.IntakeReceipt;
        var key = $"dashboard:{asset.IntakeReceiptId:N}:{asset.Id:N}";
        await db.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM [DashboardMileageReadings] WITH (UPDLOCK, HOLDLOCK) WHERE [OperationKey] = {key}", cancellationToken);
        if (await db.DashboardMileageReadings.AnyAsync(item => item.OperationKey == key, cancellationToken)) return;
        var labelled = await db.PhotoCaptureItems.AsNoTracking().AnyAsync(
            item => item.IntakeAssetId == assetId && item.Kind == "dashboard", cancellationToken);
        if (!labelled && receipt.SourceChannel == EfIntakeReceiptStore.ToCode(IntakeSourceChannel.PhotoCapture)
            && PhotoCaptureIntakeRules.TryReadMemberToken(receipt.ExternalReceiptToken, out var captureId, out var batch, out var ordinal))
            labelled = await db.PhotoCaptureItems.AsNoTracking().AnyAsync(item => item.CaptureId == captureId
                && item.Batch == batch && item.Ordinal == ordinal && item.Kind == "dashboard", cancellationToken);
        var principal = await db.Cases.AsNoTracking().Where(item => item.Id == caseId)
            .Select(item => item.Principal.Code).SingleOrDefaultAsync(cancellationToken);
        labelled |= DashboardPhotoLabels.IsDashboard(null, principal, asset.FileName);
        db.DashboardMileageReadings.Add(new DashboardMileageReadingEntity
        {
            Id = Guid.NewGuid(), IntakeReceiptId = asset.IntakeReceiptId, IntakeAssetId = asset.Id,
            ContentHash = asset.ContentHash.ToLowerInvariant(), LabelledDashboard = labelled,
            Unit = DashboardMileageUnit.Unknown.ToString(), DeclineReason = reason.ToString(),
            EngineVersion = "1", OperationKey = key
        });
    }

    private async Task UpdateAsync(DashboardPhotoClaim claim, string state, DateTimeOffset when, string? outcome,
        bool returnAttempt, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var updated = await db.ExternalWorkItems.Where(item => item.Id == claim.WorkItemId
                && item.State == ExternalWorkStatePersistence.Processing && item.LeaseToken == claim.LeaseToken)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.State, state)
                .SetProperty(item => item.DueAtUtc, when).SetProperty(item => item.LeaseToken, (string?)null)
                .SetProperty(item => item.LeaseExpiresAtUtc, (DateTimeOffset?)null)
                .SetProperty(item => item.AttemptCount, item => item.AttemptCount - (returnAttempt ? 1 : 0))
                .SetProperty(item => item.ExternalReceipt, outcome)
                .SetProperty(item => item.FailureCode, (string?)null)
                .SetProperty(item => item.FailureReason, (string?)null)
                .SetProperty(item => item.CompletedAtUtc, state == ExternalWorkStatePersistence.Completed ? when : (DateTimeOffset?)null), cancellationToken);
        if (updated != 1) throw new IntakeDependencyUnavailableException("The photo work lease was lost.");
    }

    private static string Key(Guid caseId, Guid assetId, string eventKey) =>
        $"dashboard:{caseId:N}:{assetId:N}:{CaseOperationReplay.Hash(eventKey)[..16]}";

    internal static bool TryParseKey(string key, out Guid caseId, out Guid assetId)
    {
        caseId = default; assetId = default;
        var parts = key.Split(':');
        return parts.Length == 4 && parts[0] == "dashboard" && parts[3].Length == 16
            && Guid.TryParseExact(parts[1], "N", out caseId) && Guid.TryParseExact(parts[2], "N", out assetId);
    }
}
