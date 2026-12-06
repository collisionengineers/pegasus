using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Vehicle;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>Finds the most recent answer that actually contains MOT evidence.</summary>
internal static class WorkMileageHistory
{
    internal static bool Available(VehicleLookupResult result) => result.Outcome switch
    {
        VehicleLookupOutcome.Current or VehicleLookupOutcome.Stale => true,
        VehicleLookupOutcome.Partial => result.MotTests.Count > 0
            || result.Failure?.Code is VehicleLookupFailure.DvsaNotFound or VehicleLookupFailure.DvlaNotFound,
        _ => false
    };

    internal static VehicleLookupResult Read(VehicleLookupObservationEntity item) => new(
        item.Registration, EfVehicleLookupWorkStore.ParseOutcome(item.Outcome), item.Provider, item.ProviderVersion,
        item.ResponseIdentity, item.RetrievedAtUtc, item.EffectiveAtUtc, item.SourceObservedAtUtc, null,
        EfVehicleLookupWorkStore.DeserializeMotTests(item.MotTestsJson),
        item.FailureCode is null ? null : new(item.FailureCode, item.FailureRetryable ?? false,
            item.FailureRetryAfterTicks is { } ticks ? TimeSpan.FromTicks(ticks) : null),
        EfVehicleLookupWorkStore.FirstRegisteredOn(item));

    internal static async Task<(VehicleLookupObservationEntity? Successful, bool Any)> FindAsync(
        PegasusDbContext context, Guid caseId, string registration, CancellationToken cancellationToken)
    {
        var observations = await context.VehicleLookupObservations.AsNoTracking()
            .Where(item => item.Request.CaseId == caseId && item.Registration == registration)
            .OrderByDescending(item => item.RetrievedAtUtc).ThenByDescending(item => item.RecordedAtUtc)
            .ToListAsync(cancellationToken);
        return (observations.Find(item => Available(Read(item))), observations.Count != 0);
    }
}
