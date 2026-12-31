using MotMileageEstimate = CollisionEngineers.MotMileage.MotMileageEstimate;
using Pegasus.Core.Identity;

namespace Pegasus.Core.Vehicle;

public sealed record VehicleEvidenceProvenance(
    string Provider,
    string ProviderVersion,
    string ResponseIdentity,
    DateTimeOffset RetrievedAtUtc,
    DateTimeOffset? EffectiveAtUtc,
    DateTimeOffset? SourceObservedAtUtc);

/// <summary>
/// One recorded lookup answer. <paramref name="Estimate"/> is the MOT mileage
/// estimate for the day it was retrieved, absent on an answer with no evidence
/// and on one recorded before the estimate existed;
/// <paramref name="EstimateDisposition"/> is the save that set aside the Case
/// mileage it filled.
/// </summary>
public sealed record VehicleLookupObservation(
    Guid Id,
    Guid WorkItemId,
    Guid CaseId,
    int AttemptNumber,
    VehicleLookupOutcome Outcome,
    string Registration,
    VehicleEvidenceProvenance Provenance,
    VehicleDetails? Vehicle,
    IReadOnlyList<MotTestObservation> MotTests,
    VehicleMileageCalculation? Mileage,
    MotMileageEstimate? Estimate,
    VehicleLookupFailure? Failure,
    DateTimeOffset RecordedAtUtc,
    MotMileageEstimateDisposition? EstimateDisposition = null,
    CollisionEngineers.MotMileage.MotMileageNoFillReason? EstimateNoFillReason = null);

public sealed record ConfirmedVehicleField<T>(
    T Value,
    string SourceKind,
    string SourceIdentity,
    string SourceLabel,
    string PolicyKey,
    int PolicyVersion,
    string ConfirmedByActor,
    DateTimeOffset ConfirmedAtUtc,
    VehicleEvidenceProvenance? ExternalProvenance)
    where T : notnull;

public sealed record ConfirmedVehicleEvidence(
    // Vehicle fields are confirmed independently. A workspace save that leaves
    // an accepted registration Fact unchanged must not manufacture a second,
    // confirmed registration merely because staff corrected the make.
    ConfirmedVehicleField<string>? Registration,
    ConfirmedVehicleField<string>? Make,
    ConfirmedVehicleField<string>? Model,
    ConfirmedVehicleField<long>? Mileage,
    ConfirmedVehicleField<VehicleMileageUnit>? MileageUnit);

public sealed record CaseVehicleEvidence(
    Guid CaseId,
    ConfirmedVehicleEvidence? Confirmed,
    VehicleLookupObservation? LatestObservation,
    IReadOnlyList<VehicleLookupObservation> Observations);

public sealed record RequestVehicleLookupCommand(
    Guid CaseId,
    long ExpectedCaseVersion,
    string Registration,
    ActionActor Actor,
    string OperationKey,
    string EditLeaseToken)
{
    /// <summary>The fingerprint of a connector's original request, retained separately from the command's replay identity.</summary>
    public string? CallerRequestHash { get; init; }
}

public sealed record RequestedVehicleLookup(
    Guid WorkItemId,
    Guid CaseId,
    string Registration,
    VehicleLookupWorkState State,
    long ResultingCaseVersion,
    bool IsReplay);

public sealed record VehicleLookupAvailability(bool RequestsEnabled, string Mode)
{
    public static VehicleLookupAvailability Unavailable { get; } =
        new(false, "unavailable");

    public static VehicleLookupAvailability DevelopmentOfflineReplay { get; } =
        new(true, "development_offline_replay");

    public static VehicleLookupAvailability ProductionLive { get; } =
        new(true, "production_live");
}

public interface IRequestVehicleLookup
{
    Task<RequestedVehicleLookup> ExecuteAsync(
        RequestVehicleLookupCommand command,
        CancellationToken cancellationToken);

    /// <summary>The lookup an identical connector call already requested, or null when none is recorded.</summary>
    Task<RequestedVehicleLookup?> FindReplayAsync(
        Guid caseId, string operationKey, ActionActor actor, string callerRequestHash, CancellationToken cancellationToken) =>
        Task.FromResult<RequestedVehicleLookup?>(null);
}

public interface IRequestVehicleLookupStore
{
    Task<RequestedVehicleLookup> RequestAsync(
        RequestVehicleLookupCommand command,
        CancellationToken cancellationToken);

    /// <summary>
    /// The lookup requested by the connector call with this fingerprint, or null when none is
    /// recorded; a different request under the key is a conflict.
    /// </summary>
    Task<RequestedVehicleLookup?> FindCallerReplayAsync(
        Guid caseId, string operationKey, string callerRequestHash, CancellationToken cancellationToken) =>
        Task.FromResult<RequestedVehicleLookup?>(null);
}

public interface IVehicleEvidenceQueries
{
    Task<CaseVehicleEvidence?> GetAsync(Guid caseId, CancellationToken cancellationToken);
}

public sealed class RequestVehicleLookup(
    IRequestVehicleLookupStore store,
    VehicleLookupAvailability availability,
    Pegasus.Core.Custody.ICommittedExternalWorkPublisher committedExternalWorkPublisher) : IRequestVehicleLookup
{
    private readonly IRequestVehicleLookupStore store =
        store ?? throw new ArgumentNullException(nameof(store));
    private readonly VehicleLookupAvailability availability =
        availability ?? throw new ArgumentNullException(nameof(availability));

    public async Task<RequestedVehicleLookup> ExecuteAsync(
        RequestVehicleLookupCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ValidateCaseMutation(
            command.CaseId,
            command.ExpectedCaseVersion,
            command.Actor,
            command.OperationKey,
            command.EditLeaseToken);
        if (!availability.RequestsEnabled)
        {
            throw new VehicleLookupUnavailableException(availability.Mode);
        }

        var registration = new VehicleLookupRequest(command.Registration).Registration;
        var outcome = await store.RequestAsync(
            command with
            {
                Registration = registration,
                OperationKey = command.OperationKey.Trim(),
                EditLeaseToken = command.EditLeaseToken.Trim()
            },
            cancellationToken);
        await committedExternalWorkPublisher.PublishAsync(outcome.WorkItemId, cancellationToken);
        return outcome;
    }

    public Task<RequestedVehicleLookup?> FindReplayAsync(
        Guid caseId, string operationKey, ActionActor actor, string callerRequestHash, CancellationToken cancellationToken)
    {
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        return availability.RequestsEnabled
            ? store.FindCallerReplayAsync(caseId, operationKey, callerRequestHash, cancellationToken)
            : throw new VehicleLookupUnavailableException(availability.Mode);
    }

    internal static void ValidateCaseMutation(
        Guid caseId,
        long expectedCaseVersion,
        ActionActor actor,
        string operationKey,
        string editLeaseToken)
    {
        if (caseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(caseId));
        }
        if (expectedCaseVersion < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(expectedCaseVersion),
                "The expected case version cannot be negative.");
        }

        ArgumentNullException.ThrowIfNull(actor);
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        RequireText(operationKey, 100, "An operation key is required.", nameof(operationKey));
        RequireText(
            editLeaseToken,
            128,
            "An active edit lease token is required.",
            nameof(editLeaseToken));
    }

    internal static void RequireText(
        string value,
        int maximumLength,
        string message,
        string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException(message, parameterName);
        }
        if (value.Trim().Length > maximumLength)
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                $"The value cannot exceed {maximumLength} characters.");
        }
    }
}

public sealed class VehicleLookupUnavailableException(string mode)
    : InvalidOperationException("Vehicle lookup is unavailable in the current runtime profile.")
{
    public string Mode { get; } = mode;
}

public sealed class VehicleOperationConflictException(Guid caseId, string operationKey)
    : InvalidOperationException(
        $"Operation '{operationKey}' was already applied to case '{caseId}' with different vehicle inputs.")
{
    public Guid CaseId { get; } = caseId;
    public string OperationKey { get; } = operationKey;
}

public sealed class AcceptedVehicleRegistrationRequiredException(Guid caseId)
    : InvalidOperationException(
        $"Case '{caseId}' must have exactly one accepted canonical vehicle registration before lookup.");

public sealed class AcceptedVehicleRegistrationConflictException(Guid caseId)
    : InvalidOperationException(
        $"Case '{caseId}' already has a different accepted vehicle registration. Use an explicit correction operation.");

/// <summary>An external answer was for a registration the work no longer holds.</summary>
public sealed class StaleVehicleAnswerException(Guid caseId) : InvalidOperationException
{
    public Guid CaseId { get; } = caseId;
}

/// <summary>
/// The store boundary for the automatic-lookup sweep: enqueue one lookup for
/// every active case whose current registration has no request yet, up to the
/// batch limit, and report how many were enqueued.
/// </summary>
public interface IAutomaticVehicleLookupStore
{
    Task<int> EnqueueDueAsync(int maximumItems, CancellationToken cancellationToken);
}

/// <summary>
/// Enqueues a vehicle lookup automatically whenever a case has a known current
/// registration (confirmed, else an extracted fact) that has never been looked
/// up — so DVSA/DVLA evidence and the mileage estimate arrive without a staff
/// request. Idempotent per case and registration; a corrected registration is
/// a new pair and gets one new lookup. Does nothing where lookups are not
/// composed.
/// </summary>
/// <remarks>
/// Case creation (manual entry and intake acceptance) now enqueues and
/// publishes the same work item inside its own transaction, so a new Case does
/// not wait for this sweep. The sweep remains the recovery path — a lost
/// publication, a registration corrected later, a Case created before the
/// creation-time enqueue existed — and stays idempotent with it because both
/// paths write the same (CaseId, Registration) request row under the same
/// operation key and fingerprint.
/// </remarks>
public sealed class ReconcileAutomaticVehicleLookups(
    IAutomaticVehicleLookupStore store,
    VehicleLookupAvailability availability)
{
    private readonly IAutomaticVehicleLookupStore store =
        store ?? throw new ArgumentNullException(nameof(store));
    private readonly VehicleLookupAvailability availability =
        availability ?? throw new ArgumentNullException(nameof(availability));

    public Task<int> ExecuteAsync(int maximumItems, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumItems);
        return availability.RequestsEnabled
            ? store.EnqueueDueAsync(maximumItems, cancellationToken)
            : Task.FromResult(0);
    }
}
