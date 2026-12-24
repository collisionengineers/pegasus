using System.Globalization;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;

namespace Pegasus.Core.Vehicle;

/// <summary>A value of one looked-up answer that a person may take onto the Case.</summary>
public enum VehicleLookupPick
{
    Make,
    Model,
    Year,
    VehicleType,
    EngineCc,
    Fuel,
    Colour,
    TaxExpiry,
    MotExpiry,
    Mileage
}

/// <summary>One press of the Case page's DVLA and DVSA lookup.</summary>
public sealed record PressVehicleLookupCommand(
    Guid CaseId,
    long ExpectedCaseVersion,
    string Registration,
    ActionActor Actor,
    string OperationKey,
    string EditLeaseToken);

/// <summary>The values a person ticked from one recorded answer.</summary>
public sealed record ApplyVehicleLookupPicksCommand(
    Guid CaseId,
    long ExpectedCaseVersion,
    Guid ObservationId,
    IReadOnlyList<VehicleLookupPick> Picks,
    ActionActor Actor,
    string OperationKey,
    string EditLeaseToken);

/// <summary>
/// The Case's version after the picks, and the edit session's next lease when
/// the picks changed it.
/// </summary>
public sealed record AppliedVehicleLookupPicks(long Version, CaseSessionLease? SessionLease);

/// <summary>
/// A recorded press: its answer, the Case's version once it was recorded, and
/// the lease the edit session carries on with. Null when a repeated press finds
/// the person no longer holding one.
/// </summary>
public sealed record RecordedVehicleLookupPress(
    VehicleLookupObservation Observation,
    long Version,
    CaseSessionLease? SessionLease);

public interface IVehicleLookupPressStore
{
    /// <summary>
    /// Refuses a press that may not be recorded, before DVLA or DVSA is asked,
    /// and answers a repeated press with what it recorded. Null when the press
    /// is new and may go on.
    /// </summary>
    Task<RecordedVehicleLookupPress?> PreflightPressAsync(
        PressVehicleLookupCommand command,
        CancellationToken cancellationToken);

    /// <summary>
    /// Records a pressed lookup as a settled lookup: its work item, its request
    /// and its observation. The figures already kept for the Case's mileage are
    /// checked again against the MOT history it brought, as an automatic answer
    /// checks them; its own MOT figure is not offered, and no other value on the
    /// Case changes. Only when the mileage changes does the Case's version
    /// advance and the edit session go on with its next lease.
    /// </summary>
    Task<RecordedVehicleLookupPress> RecordPressAsync(
        PressVehicleLookupCommand command,
        VehicleLookupProcessedOutcome outcome,
        VehicleLookupWorkState state,
        CancellationToken cancellationToken);

    Task<AppliedVehicleLookupPicks> ApplyPicksAsync(
        ApplyVehicleLookupPicksCommand command,
        CancellationToken cancellationToken);
}

public static class VehicleLookupPicks
{
    /// <summary>
    /// Whether the Case already holds an offered value: the same text, letter
    /// case included, surrounding spaces aside. The same figure in kilometres
    /// is not the offered mileage.
    /// </summary>
    public static bool Matches(VehicleLookupPick pick, string offered, string? held, string? heldMileageUnit) =>
        string.Equals(held?.Trim(), offered.Trim(), StringComparison.Ordinal)
        && (pick != VehicleLookupPick.Mileage
            || !(CaseOdometer.TryParseUnit(heldMileageUnit, out var unit) && unit == CaseOdometerUnit.Kilometres));

    /// <summary>
    /// Whether the dialog says every value is an exact match: the answer gave
    /// values and the Case already holds each of them. A row the answer gave
    /// no value for says why and does not count against it.
    /// </summary>
    public static bool AllMatch(
        IReadOnlyDictionary<VehicleLookupPick, string> offered,
        IReadOnlyDictionary<VehicleLookupPick, string?> held,
        string? heldMileageUnit)
    {
        ArgumentNullException.ThrowIfNull(offered);
        ArgumentNullException.ThrowIfNull(held);
        return offered.Count > 0
            && offered.All(item =>
                Matches(item.Key, item.Value, held.GetValueOrDefault(item.Key), heldMileageUnit));
    }

    /// <summary>
    /// The values one answer offers, as the Case would hold them. A value the
    /// answer does not carry offers no row. The mileage is the MOT figure in
    /// miles: the exact reading, or the estimate where the package fills one.
    /// </summary>
    public static IReadOnlyDictionary<VehicleLookupPick, string> Offered(VehicleLookupObservation observation)
    {
        ArgumentNullException.ThrowIfNull(observation);
        var vehicle = observation.Vehicle;
        var derived = VehicleLookupFillPolicy.DerivedAssessmentWrites(new(
            observation.Registration,
            observation.Outcome,
            observation.Provenance.Provider,
            observation.Provenance.ProviderVersion,
            observation.Provenance.ResponseIdentity,
            observation.Provenance.RetrievedAtUtc,
            observation.Provenance.EffectiveAtUtc,
            observation.Provenance.SourceObservedAtUtc,
            vehicle,
            observation.MotTests,
            observation.Failure));
        var offered = new Dictionary<VehicleLookupPick, string>();

        void Offer(VehicleLookupPick pick, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                offered[pick] = value;
            }
        }

        Offer(VehicleLookupPick.Make, vehicle?.Make);
        Offer(VehicleLookupPick.Model, vehicle?.Model);
        Offer(VehicleLookupPick.Year, vehicle?.ManufactureYear?.ToString(CultureInfo.InvariantCulture));
        Offer(VehicleLookupPick.VehicleType, VehicleTypePolicy.Classify(vehicle));
        Offer(VehicleLookupPick.EngineCc, derived.GetValueOrDefault(AssessmentVocabulary.VehicleEngineCc));
        Offer(VehicleLookupPick.Fuel, derived.GetValueOrDefault(AssessmentVocabulary.VehicleFuel));
        Offer(VehicleLookupPick.Colour, derived.GetValueOrDefault(AssessmentVocabulary.VehicleColour));
        Offer(VehicleLookupPick.TaxExpiry, derived.GetValueOrDefault(AssessmentVocabulary.VehicleTaxExpiry));
        Offer(VehicleLookupPick.MotExpiry, derived.GetValueOrDefault(AssessmentVocabulary.VehicleMotExpiry));
        Offer(
            VehicleLookupPick.Mileage,
            observation.Estimate is { } estimate
                ? MotMileagePackage.FillMiles(estimate)?.ToString(CultureInfo.InvariantCulture)
                : null);
        return offered;
    }
}

/// <summary>
/// The Case page's lookup button: asks DVLA and DVSA now, for the registration
/// the Case holds, records the answer for the person to pick from, and checks
/// the Case's kept mileage figures against its MOT history.
/// A recorded press stops the automatic lookup for that Case and registration
/// from filling what the person left. While a press is still in flight the
/// automatic lookup runs as it would and fills under its own rules.
/// </summary>
public sealed class PressVehicleLookup(
    VehicleTools tools,
    IVehicleLookupPressStore store,
    VehicleLookupAvailability availability,
    TimeProvider timeProvider)
{
    public async Task<RecordedVehicleLookupPress> ExecuteAsync(
        PressVehicleLookupCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        RequestVehicleLookup.ValidateCaseMutation(
            command.CaseId,
            command.ExpectedCaseVersion,
            command.Actor,
            command.OperationKey,
            command.EditLeaseToken);
        if (!availability.RequestsEnabled)
        {
            throw new VehicleLookupUnavailableException(availability.Mode);
        }

        // What is typed is what is looked up, spaces and letter case aside.
        var registration = VehicleTools.Registration(command.Registration)?.Registration
            ?? throw new ArgumentException("The vehicle registration is invalid.", nameof(command));
        var press = command with
        {
            Registration = registration,
            OperationKey = command.OperationKey.Trim(),
            EditLeaseToken = command.EditLeaseToken.Trim()
        };
        if (await store.PreflightPressAsync(press, cancellationToken) is { } recorded)
        {
            return recorded;
        }

        // A registration always has an answer: only one that is not gives none.
        // A provider that fails to answer is recorded as a failed lookup, as the
        // Worker records one; nothing retries it.
        VehicleLookupProcessedOutcome outcome;
        try
        {
            outcome = (await tools.LookUpAsync(command.Actor, registration, cancellationToken))!;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested
            && ProcessQueuedVehicleLookup.IsDependencyFailure(exception))
        {
            outcome = VehicleLookupProcessedOutcome.Derive(
                ProcessQueuedVehicleLookup.DependencyFailure(registration, timeProvider.GetUtcNow()));
        }

        return await store.RecordPressAsync(
            press,
            outcome,
            // A press is asked once: nothing retries it.
            ProcessQueuedVehicleLookup.SettledState(outcome.Result),
            cancellationToken);
    }
}

/// <summary>Writes the ticked values of one recorded answer onto the Case.</summary>
public sealed class ApplyVehicleLookupPicks(IVehicleLookupPressStore store)
{
    public Task<AppliedVehicleLookupPicks> ExecuteAsync(
        ApplyVehicleLookupPicksCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(command.Picks);
        RequestVehicleLookup.ValidateCaseMutation(
            command.CaseId,
            command.ExpectedCaseVersion,
            command.Actor,
            command.OperationKey,
            command.EditLeaseToken);
        if (command.ObservationId == Guid.Empty)
        {
            throw new ArgumentException("A lookup identifier is required.", nameof(command));
        }
        if (command.Picks.Any(pick => !Enum.IsDefined(pick)))
        {
            throw new ArgumentException("A lookup value is not recognised.", nameof(command));
        }

        return store.ApplyPicksAsync(
            command with
            {
                Picks = [.. command.Picks.Distinct().Order()],
                OperationKey = command.OperationKey.Trim(),
                EditLeaseToken = command.EditLeaseToken.Trim()
            },
            cancellationToken);
    }
}
