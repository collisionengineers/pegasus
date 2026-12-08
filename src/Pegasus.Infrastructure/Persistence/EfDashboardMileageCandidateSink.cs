using CollisionEngineers.MotMileage;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Reports;
using Pegasus.Core.Vehicle;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>Offers each retained photo reading under the Case's existing mileage lock.</summary>
public sealed class EfDashboardMileageCandidateSink(
    IDbContextFactory<PegasusDbContext> factory, TimeProvider clock) : IDashboardMileageCandidateSink
{
    private static readonly string[] AffectedFields = [CaseDataFieldNames.VehicleMileage, CaseDataFieldNames.VehicleMileageUnit];

    public async Task OfferAsync(IntakeReceipt receipt, DashboardMileageReading reading, CancellationToken cancellationToken)
    {
        var caseId = receipt.CurrentCaseId ?? receipt.DeclaredCaseId;
        if (caseId is null || reading.Figure is null) return;
        await using var context = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, caseId.Value, cancellationToken);
        var workflow = await context.CaseWorkflows.Include(item => item.Case)
            .SingleOrDefaultAsync(item => item.CaseId == caseId, cancellationToken);
        if (workflow is null || workflow.ArchivedAtUtc is not null
            || !Enum.TryParse<CaseLifecycleState>(workflow.State, false, out var state)
            || CaseLifecycleRules.IsTerminal(state)) return;
        var workId = await CaseWorkScope.CurrentIdAsync(context, caseId.Value, cancellationToken);
        var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: true)
            .SingleOrDefaultAsync(item => item.WorkId == workId, cancellationToken);
        var asset = await context.IntakeAssets.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == reading.IntakeAssetId, cancellationToken);
        if (snapshot is null || asset is null) return;
        // PhotoCaptureItem.TakenAtUtc comes from file metadata, not a verified
        // capture time. Judge every photo at the receipt's actual arrival time.
        var observedAt = receipt.ReceivedAtUtc;
        var now = clock.GetUtcNow();
        var registration = CaseDataFieldWriter.Registration(snapshot);
        var unit = reading.Unit switch
        {
            DashboardMileageUnit.Miles => VehicleMileageUnit.Miles,
            DashboardMileageUnit.Kilometres => VehicleMileageUnit.Kilometres,
            _ => (VehicleMileageUnit?)null
        };
        var source = reading.LabelledDashboard ? MileageCandidateSource.Dashboard : MileageCandidateSource.UnlabelledPhoto;
        var offer = new WorkMileageOffer(source, reading.Figure, unit, CaseDataCodes.IntakeEvidence,
            reading.IntakeAssetId.ToString("D"), asset.FileName, "dashboard-mileage", 1, observedAt, null,
            RecordedAtUtc: now, ReaderVersion: reading.EngineVersion, ReadingDateSource: "ReceiptReceived");
        if (unit is null && registration is not null)
            offer = await InferUnitAsync(context, caseId.Value, registration, offer, cancellationToken);
        var mileageBefore = CaseDataFieldValues.Accepted(snapshot.Fields, CaseDataFieldNames.VehicleMileage);
        var unitBefore = CaseDataFieldValues.Accepted(snapshot.Fields, CaseDataFieldNames.VehicleMileageUnit);
        var beforeVehicle = EfVehicleLookupWorkStore.ReportVehicleDependencies(snapshot.Fields);
        var changed = await WorkMileageWriter.OfferAsync(context, caseId.Value, workId, snapshot.Fields, offer, cancellationToken);
        var freshness = CaseReportFreshness.ClassifyVehicle(
            beforeVehicle, EfVehicleLookupWorkStore.ReportVehicleDependencies(snapshot.Fields));
        if (changed)
        {
            var beforeVersion = workflow.Version;
            CaseMutationGuard.Advance(workflow);
            var operationKey = $"dashboard-mileage:{reading.IntakeAssetId:N}:{reading.EngineVersion}";
            CaseMutationHistory.Add(context, workflow, ActionActor.SystemWorker("dashboard-reader"), operationKey,
                asset.FileName, EfVehicleCaptureFill.EventType, CaseOperationReplay.Hash(operationKey), beforeVersion, workflow.Version,
                JsonSerializer.Serialize(new { Mileage = mileageBefore, Unit = unitBefore }),
                JsonSerializer.Serialize(new
                {
                    Mileage = CaseDataFieldValues.Accepted(snapshot.Fields, CaseDataFieldNames.VehicleMileage),
                    Unit = CaseDataFieldValues.Accepted(snapshot.Fields, CaseDataFieldNames.VehicleMileageUnit)
                }), "dashboard-mileage/v1", now);
            context.CaseWorkflowEvents.Local.Single(item => item.CaseId == caseId && item.OperationKey == operationKey)
                .ResultJson = JsonSerializer.Serialize(new { Facts = AffectedFields });
            if (freshness.IsStale)
            {
                await EfCaseReportGenerationStore.MarkWorkStaleAsync(context, caseId.Value, workId,
                    freshness.ReasonCode!, now, cancellationToken);
            }
            if (workId == caseId)
            {
                CaseInstructionCompleteness.CompleteIfPresent(snapshot);
                await CaseInstructionCompleteness.ApplyReadinessAsync(context, workflow, snapshot, now, cancellationToken);
            }
        }
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task<WorkMileageOffer> InferUnitAsync(PegasusDbContext context, Guid caseId,
        string registration, WorkMileageOffer offer, CancellationToken cancellationToken)
    {
        var (lookup, _) = await WorkMileageHistory.FindAsync(context, caseId, registration, cancellationToken);
        if (lookup is null) return offer with { Check = MileageCheckOutcome.CannotCheck,
            CheckReason = MileageDecisionReason.LookupUnavailable.ToString(), CheckVerdict = MotMileageRangeOutcome.CannotCheck.ToString() };
        var history = EfVehicleLookupWorkStore.DeserializeMotTests(lookup.MotTestsJson);
        var firstRegistered = EfVehicleLookupWorkStore.FirstRegisteredOn(lookup);
        var candidate = new WorkMileageCandidate(Guid.Empty, offer.Source, offer.Value, null, offer.ObservedAtUtc,
            offer.Registration, MileageCandidateQualifier.Reading, MileageCheckOutcome.NotCheckedYet);
        var inference = MotMileagePackage.InferPhotoUnit(history, candidate, firstRegistered);
        if (inference.Unit is { } unit) return offer with { Unit = unit };
        return offer with { Check = inference.BothFailed ? MileageCheckOutcome.Failed : MileageCheckOutcome.CannotCheck,
            CheckReason = DashboardDeclineReason.AmbiguousUnit.ToString(),
            CheckVerdict = inference.BothFailed ? nameof(MileageCheckOutcome.Failed) : MotMileageRangeOutcome.CannotCheck.ToString(),
            FloorMiles = inference.MilesCheck.FloorMiles, CeilingMiles = inference.MilesCheck.CeilingMiles, ObservationId = lookup.Id };
    }
}
