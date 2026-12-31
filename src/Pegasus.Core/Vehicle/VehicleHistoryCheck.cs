using System.Globalization;
using System.Text;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;

namespace Pegasus.Core.Vehicle;

/// <summary>
/// One MIAFTR (condition) entry a history check found, as the provider names
/// it: its category, its theft status and its loss date. Any value may
/// be absent. An entry the insurer has since removed is never carried.
/// </summary>
public sealed record VehicleWriteOffRecord(
    string? Category,
    string? TheftStatus,
    DateOnly? LossDate);

/// <summary>
/// A vehicle imported from outside the EU, with the year it was first
/// registered in the UK and its year of manufacture where known.
/// </summary>
public sealed record VehicleImportRecord(int? FirstRegisteredInUkYear, int? ManufactureYear);

/// <summary>
/// A history check's answer: the vehicle was found, with its MIAFTR entries,
/// (none for a clean vehicle), whether a plate change is on record,
/// whether it was imported from outside the EU and whether it has no DVLA
/// registration; or the provider holds no vehicle for the registration.
/// </summary>
public sealed record VehicleHistoryCheckResult(
    bool VehicleFound,
    IReadOnlyList<VehicleWriteOffRecord> WriteOffs,
    bool PlateChangeOnRecord = false,
    VehicleImportRecord? ImportedFromOutsideEu = null,
    bool NoDvlaRegistration = false)
{
    public static VehicleHistoryCheckResult NotFound { get; } = new(false, []);

    public static VehicleHistoryCheckResult Found(
        IReadOnlyList<VehicleWriteOffRecord> writeOffs,
        bool plateChangeOnRecord = false,
        VehicleImportRecord? importedFromOutsideEu = null,
        bool noDvlaRegistration = false) =>
        new(
            true,
            writeOffs ?? throw new ArgumentNullException(nameof(writeOffs)),
            plateChangeOnRecord,
            importedFromOutsideEu,
            noDvlaRegistration);
}

/// <summary>
/// The connected vehicle history provider: Experian. A host that
/// registers none offers no Run Experian check, and the Vehicle history
/// area says Experian is not connected.
/// </summary>
public interface IVehicleHistoryCheckProvider
{
    Task<VehicleHistoryCheckResult> CheckAsync(string registration, CancellationToken cancellationToken);
}

/// <summary>
/// The paid answers, one for a Case and registration, waiting to be recorded
/// or already recorded. The save that records one marks it with the Case
/// version it made, in the save's own transaction.
/// </summary>
public interface IVehicleHistoryCheckAnswers
{
    /// <summary>
    /// Waits until no other check of this Case and registration is running,
    /// and holds that until disposed.
    /// </summary>
    Task<IAsyncDisposable> HoldAsync(Guid caseId, string registration, CancellationToken cancellationToken);

    /// <summary>
    /// The answer a check that began with the Case at
    /// <paramref name="observedVersion"/> uses: one not yet recorded, or one
    /// first recorded since that version.
    /// </summary>
    Task<VehicleHistoryCheckResult?> FindAsync(
        Guid caseId,
        string registration,
        long observedVersion,
        CancellationToken cancellationToken);

    /// <summary>
    /// Whether <paramref name="check"/> is already recorded under its operation
    /// key; a key that recorded a different request is a conflict. The fields
    /// the provider's answer fills are not part of the comparison.
    /// </summary>
    Task<bool> IsRecordedAsync(SaveAssessmentRequest check, CancellationToken cancellationToken);

    /// <summary>Keeps the answer, not yet recorded, in place of an earlier one.</summary>
    Task KeepAsync(
        Guid caseId,
        string registration,
        VehicleHistoryCheckResult answer,
        CancellationToken cancellationToken);
}

/// <summary>
/// The check could not answer: no provider is connected, or the connected one
/// failed. The page says the same either way, and the provider logs why.
/// </summary>
public sealed class VehicleHistoryCheckUnavailableException(Exception? innerException = null)
    : InvalidOperationException("No vehicle history check could answer.", innerException);

/// <summary>What one press of Run Experian check did.</summary>
public enum VehicleHistoryCheckOutcome
{
    /// <summary>The Vehicle history text now holds the check's wording.</summary>
    Recorded,

    /// <summary>Experian holds no vehicle for the registration; nothing was written.</summary>
    NotFound,
}

/// <summary>
/// The Vehicle history text a check records. It is Case data, printed by the report
/// verbatim, and carries none of Experian's guidance to look at another part
/// of its answer.
/// </summary>
public static class VehicleHistoryCheckNarrative
{
    /// <summary>A clean vehicle (the reference reports' sentence without "AutoCheck").</summary>
    public const string Clean =
        "We confirm having checked this vehicle on the Experian database and there is no record of any adverse history.";

    /// <summary>The lead sentence when anything was found.</summary>
    public const string FoundLead = "According to the Experian database:";

    /// <summary>A plate change on record (without Experian's guidance).</summary>
    public const string PlateChangeLine = "There is a plate change on record.";

    /// <summary>A vehicle with no DVLA registration, Experian's message 29.</summary>
    public const string NoDvlaRegistrationLine = "There is no DVLA registration for this vehicle.";

    private const string ImportLine = "The vehicle was imported from outside the EU.";

    /// <summary>
    /// The clean sentence when nothing was found; otherwise the lead sentence,
    /// then the MIAFTR entries newest first: one entry as
    /// <c>An entry exists on the MIAFTR register: {entry}</c>, several under
    /// <c>There are {n} entries on the MIAFTR register, the most recent with a
    /// loss dated {dd/MM/yyyy}:</c>, each entry as
    /// <c>{Category} - {Theft status} - loss dated {dd/MM/yyyy}.</c> with an
    /// absent value left out; then the plate change, import and no DVLA
    /// registration lines that apply.
    /// </summary>
    public static string Compose(VehicleHistoryCheckResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var lines = new List<string>();
        var entries = result.WriteOffs
            .OrderByDescending(record => record.LossDate ?? DateOnly.MinValue)
            .ToList();
        if (entries.Count == 1)
        {
            lines.Add("An entry exists on the MIAFTR register: " + Entry(entries[0]));
        }
        else if (entries.Count > 1)
        {
            lines.Add(entries[0].LossDate is { } latest
                ? string.Create(
                    CultureInfo.InvariantCulture,
                    $"There are {entries.Count} entries on the MIAFTR register, the most recent with a loss dated {Date(latest)}:")
                : string.Create(CultureInfo.InvariantCulture, $"There are {entries.Count} entries on the MIAFTR register:"));
            lines.AddRange(entries.Select(Entry));
        }

        if (result.PlateChangeOnRecord)
        {
            lines.Add(PlateChangeLine);
        }

        if (result.ImportedFromOutsideEu is { } import)
        {
            var line = new StringBuilder(ImportLine);
            if (import.FirstRegisteredInUkYear is { } registered && import.ManufactureYear is { } made)
            {
                line.Append(CultureInfo.InvariantCulture, $" It was first registered in the UK in {registered}; its year of manufacture is {made}.");
            }
            else if (import.FirstRegisteredInUkYear is { } registeredOnly)
            {
                line.Append(CultureInfo.InvariantCulture, $" It was first registered in the UK in {registeredOnly}.");
            }
            else if (import.ManufactureYear is { } madeOnly)
            {
                line.Append(CultureInfo.InvariantCulture, $" Its year of manufacture is {madeOnly}.");
            }

            lines.Add(line.ToString());
        }

        if (result.NoDvlaRegistration)
        {
            lines.Add(NoDvlaRegistrationLine);
        }

        return lines.Count == 0 ? Clean : FoundLead + "\n" + string.Join('\n', lines);
    }

    private static string Entry(VehicleWriteOffRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var parts = new List<string>(3);
        if (Words(record.Category) is { } category)
        {
            parts.Add(category);
        }

        if (Words(record.TheftStatus) is { } theft)
        {
            parts.Add(theft);
        }

        if (record.LossDate is { } lossDate)
        {
            parts.Add("loss dated " + Date(lossDate));
        }

        return string.Join(" - ", parts) + ".";
    }

    private static string Date(DateOnly date) => date.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);

    /// <summary>
    /// Experian's capitals in the reports' case: "CAT S STRUCTURAL DAMAGE" is
    /// "Cat S Structural Damage", "NON-STRUCTURE" is "Non-Structure"; a
    /// one-letter word stays a capital.
    /// </summary>
    private static string? Words(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return string.Join(' ', value.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(word =>
            string.Join('-', word.Split('-').Select(part => part.Length <= 1
                ? part.ToUpperInvariant()
                : char.ToUpperInvariant(part[0]) + part[1..].ToLowerInvariant()))));
    }
}

public sealed record RunVehicleHistoryCheckRequest(
    Guid CaseId,
    long ExpectedVersion,
    ActionActor Actor,
    string OperationKey,
    string EditLeaseToken,
    string Registration)
{
    /// <summary>The fingerprint of a connector's original request, retained separately from the command's replay identity.</summary>
    public string? CallerRequestHash { get; init; }
}

/// <summary>
/// Run Experian check: asks the connected provider about the
/// current work's accepted registration and records the answer's wording as
/// the work's Vehicle history, together with whether any write-off was found so
/// Valuation pre-selects Previous total loss while no valuation is saved, through
/// the same assessment save, guards and history as a staff edit. A vehicle
/// Experian does not hold writes nothing. The answer is kept before the save,
/// so a refused save loses nothing: the next check at that registration
/// records the kept answer without asking Experian again. One check runs at a
/// time for a Case and registration, and one made before an answer was
/// recorded uses that answer.
/// </summary>
public sealed class RunVehicleHistoryCheck(
    IEnumerable<IVehicleHistoryCheckProvider> providers,
    ICaseDataQueries caseData,
    SaveAssessment saveAssessment,
    IVehicleHistoryCheckAnswers answers)
{
    /// <summary>The reason the Case history records for the save.</summary>
    public const string Reason = "Experian vehicle history check recorded.";

    private readonly IVehicleHistoryCheckProvider? _provider =
        (providers ?? throw new ArgumentNullException(nameof(providers))).SingleOrDefault();
    private readonly ICaseDataQueries _caseData =
        caseData ?? throw new ArgumentNullException(nameof(caseData));
    private readonly SaveAssessment _saveAssessment =
        saveAssessment ?? throw new ArgumentNullException(nameof(saveAssessment));
    private readonly IVehicleHistoryCheckAnswers _answers =
        answers ?? throw new ArgumentNullException(nameof(answers));

    /// <summary>Whether a provider is connected, so the page offers the check only where it can run.</summary>
    public bool IsConnected => _provider is not null;

    /// <summary>
    /// The current work's accepted registration, the one the check checks:
    /// confirmed, else the intake fact; never a suggestion. Null or blank when
    /// the work has none, so there is nothing to check.
    /// </summary>
    public static string? AcceptedRegistration(CaseDataProjection data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return (data.Vehicle.Registration.Confirmed ?? data.Vehicle.Registration.Fact)?.Value;
    }

    /// <summary>
    /// Whether an identical connector call already recorded its answer. A check Experian held no
    /// vehicle for wrote nothing, so its repeat is a new check.
    /// </summary>
    public Task<bool> FindReplayAsync(
        Guid caseId, string operationKey, ActionActor actor, string callerRequestHash, CancellationToken cancellationToken)
    {
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        return _provider is null
            ? throw new VehicleHistoryCheckUnavailableException()
            : _saveAssessment.FindReplayAsync(caseId, operationKey, actor, callerRequestHash, cancellationToken);
    }

    public async Task<VehicleHistoryCheckOutcome> ExecuteAsync(
        RunVehicleHistoryCheckRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Actor);
        StaffAuthorization.Require(request.Actor, StaffAccessRight.PerformCasework);
        if (request.CaseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.OperationKey))
        {
            throw new ArgumentException("An operation key is required.", nameof(request));
        }

        // What is typed is what is checked, spaces and letter case aside, and the
        // Case may hold its registration with a space.
        var registration = VehicleTools.Registration(request.Registration)?.Registration
            ?? throw new ArgumentException("The vehicle registration is invalid.", nameof(request));
        var provider = _provider ?? throw new VehicleHistoryCheckUnavailableException();
        var data = await _caseData.GetAsync(request.CaseId, CaseWorkSelector.Current, cancellationToken)
            ?? throw new KeyNotFoundException($"Case '{request.CaseId}' was not found.");
        if (!string.Equals(
                VehicleTools.Registration(AcceptedRegistration(data))?.Registration,
                registration,
                StringComparison.Ordinal))
        {
            throw new AcceptedVehicleRegistrationConflictException(request.CaseId);
        }

        // The save this check makes, less what the answer fills.
        var save = new SaveAssessmentRequest(
            request.CaseId,
            request.ExpectedVersion,
            request.Actor,
            request.OperationKey,
            Reason,
            request.EditLeaseToken,
            new Dictionary<string, string?>(StringComparer.Ordinal))
        {
            HistoryCheckRegistration = registration,
            CallerRequestHash = request.CallerRequestHash,
        };
        // One check at a time for a Case and registration, to the end of its
        // save: a second waits, then finds what the first left.
        var held = await _answers.HoldAsync(request.CaseId, registration, cancellationToken);
        var answered = false;
        try
        {
            // A repeat of a check already recorded asks and writes nothing, and
            // leaves any answer still waiting.
            if (await _answers.IsRecordedAsync(save, cancellationToken))
            {
                answered = true;
                return VehicleHistoryCheckOutcome.Recorded;
            }

            // The version read as this check began, not the caller's: an assistant
            // may still present an older one after the answer was recorded.
            var result = await _answers.FindAsync(
                request.CaseId, registration, data.Version, cancellationToken);
            if (result is null)
            {
                result = await provider.CheckAsync(registration, cancellationToken);
                ArgumentNullException.ThrowIfNull(result);
                if (!result.VehicleFound)
                {
                    answered = true;
                    return VehicleHistoryCheckOutcome.NotFound;
                }

                // The answer is paid for: it is kept even if the request is abandoned here.
                await _answers.KeepAsync(request.CaseId, registration, result, CancellationToken.None);
            }

            await _saveAssessment.ExecuteAsync(
                save with
                {
                    Fields = new Dictionary<string, string?>(StringComparer.Ordinal)
                    {
                        [AssessmentVocabulary.HistoryCheck] = VehicleHistoryCheckNarrative.Compose(result),
                    },
                    HistoryCheckPreviousTotalLoss = result.WriteOffs.Count > 0,
                },
                cancellationToken);
            answered = true;
            return VehicleHistoryCheckOutcome.Recorded;
        }
        finally
        {
            try
            {
                await held.DisposeAsync();
            }
            catch (Exception) when (answered)
            {
                // A release failure cannot undo an answer already returned by the provider.
            }
        }
    }
}
