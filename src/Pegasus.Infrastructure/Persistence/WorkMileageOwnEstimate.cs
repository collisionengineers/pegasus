using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Reports;
using Pegasus.Core.Vehicle;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// A filed estimate staff or the Automation Actor type as one of our own
/// estimates after its mileage was read as an outside estimate's: its figure
/// becomes our own estimate's on every work of the Case, so it no longer
/// stands over the figure the Case had before it (operator, 17 December 2026:
/// "no, our own estimate should never replace the mileage").
/// </summary>
internal static class WorkMileageOwnEstimate
{
    /// <summary>
    /// Moves the version's estimate-read candidates to our own estimate's
    /// source and rank, gives the Case fields that carry its figure our own
    /// estimate's policy (so the report prints the online data sentence),
    /// and decides each changed work's mileage again: the figure that stood
    /// before the estimate's comes back. A work whose report was sent keeps
    /// its mileage and sentence; only its candidates move. A report the
    /// change makes out of date is marked so.
    /// </summary>
    internal static async Task RetypeAsync(
        PegasusDbContext context,
        Guid caseId,
        Guid versionId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var versionKey = versionId.ToString("D");
        var workIds = await context.CaseWorks.Where(item => item.CaseId == caseId)
            .Select(item => item.Id).ToListAsync(cancellationToken);
        var candidates = await context.WorkMileageCandidates
            .Where(item => workIds.Contains(item.WorkId)
                && item.SourceKind == nameof(MileageCandidateSource.Document)
                && item.SourceIdentity == versionKey
                && item.PolicyKey == FiledEstimateReading.MileagePolicyKey)
            .ToListAsync(cancellationToken);
        foreach (var candidate in candidates)
        {
            candidate.SourceKind = nameof(MileageCandidateSource.OwnEstimate);
            candidate.Rank = WorkMileagePolicy.GetRank(MileageCandidateSource.OwnEstimate);
            candidate.PolicyKey = CaseVehicleMileageSourcePolicy.OwnEstimatePolicyKey;
            candidate.PolicyVersion = CaseVehicleMileageSourcePolicy.OwnEstimatePolicyVersion;
        }

        foreach (var workId in candidates.Select(item => item.WorkId).Distinct())
        {
            if (await WorkMileageSentBoundary.HasSentReportAsync(context, caseId, workId, cancellationToken))
            {
                continue;
            }

            var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: true)
                .SingleOrDefaultAsync(item => item.WorkId == workId, cancellationToken);
            if (snapshot is null)
            {
                continue;
            }

            var before = EfVehicleLookupWorkStore.ReportVehicleDependencies(snapshot.Fields);
            foreach (var field in snapshot.Fields.Where(item =>
                         item.FieldName is CaseDataFieldNames.VehicleMileage or CaseDataFieldNames.VehicleMileageUnit
                         && item.SourceKind == CaseDataCodes.IntakeEvidence
                         && item.SourceIdentity == versionKey
                         && item.PolicyKey == FiledEstimateReading.MileagePolicyKey))
            {
                field.PolicyKey = CaseVehicleMileageSourcePolicy.OwnEstimatePolicyKey;
                field.PolicyVersion = CaseVehicleMileageSourcePolicy.OwnEstimatePolicyVersion;
            }

            await WorkMileageRejudge.AgainstStoredHistoryAsync(context, snapshot, now, cancellationToken);
            var freshness = CaseReportFreshness.ClassifyVehicle(
                before, EfVehicleLookupWorkStore.ReportVehicleDependencies(snapshot.Fields));
            if (freshness.IsStale)
            {
                await EfCaseReportGenerationStore.MarkWorkStaleAsync(
                    context, caseId, workId, freshness.ReasonCode!, now, cancellationToken);
            }
        }
    }
}
