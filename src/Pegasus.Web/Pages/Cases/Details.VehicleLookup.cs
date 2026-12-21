using System.Globalization;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Vehicle;
using Pegasus.Web.Presentation;
using VehicleLabels = Pegasus.Web.Presentation.CaseWorkspaceLabels.Vehicle;

namespace Pegasus.Web.Pages.Cases;

/// <summary>One value of a pressed lookup beside what the Case holds.</summary>
public sealed record VehicleLookupDialogRow(
    VehicleLookupPick Pick,
    string Label,
    string? Held,
    OperatorLabels.SourceTagWord? HeldTag,
    string? Offered,
    OperatorLabels.SourceTagWord? OfferedTag,
    string? Note,
    bool Matches)
{
    public bool Pickable => Offered is not null && !Matches;
}

/// <summary>
/// What the lookup dialog draws for one recorded answer. <see cref="AllMatch"/>
/// is Core's: <see cref="VehicleLookupPicks.AllMatch"/>.
/// </summary>
public sealed record VehicleLookupDialogView(
    Guid ObservationId,
    string Registration,
    string Line,
    bool Answered,
    bool AllMatch,
    IReadOnlyList<VehicleLookupDialogRow> Rows)
{
    public bool AnyPickable => Rows.Any(row => row.Pickable);
}

public sealed partial class DetailsModel
{
    /// <summary>The query value the lookup dialog is drawn open by.</summary>
    public const string VehicleLookupDialogKey = "vehicle-lookup";

    /// <summary>The query value the registration question is drawn open by, without script.</summary>
    public const string RegistrationChangeDialogKey = "registration-change";
    private const string ProposedRegistrationQuery = "proposed";
    private const string EmptiedRegistrationQuery = "emptied";

    /// <summary>The registration box holds at most twenty characters.</summary>
    private static string ProposedRegistrationOf(string? typed)
    {
        var text = (typed ?? string.Empty).Trim();
        return text.Length > 20 ? text[..20] : text;
    }

    public VehicleLookupDialogView? VehicleLookup { get; private set; }

    /// <summary>
    /// The registration a refused save without script proposed; the box holds
    /// it while the question is open, so answering yes saves it.
    /// </summary>
    public string? ProposedRegistration { get; private set; }

    /// <summary>
    /// The pressed lookup the address names, for the registration the Case
    /// still holds, drawn only in the edit session that can use it.
    /// </summary>
    private async Task LoadVehicleLookupAsync(Guid caseId, CancellationToken cancellationToken)
    {
        if (OpenDialog != VehicleLookupDialogKey || !CanEditCaseData || IsPrimaryView
            || !Guid.TryParse(Request.Query["observation"], out var observationId)
            || (VehicleSection?.Data ?? Case?.Data) is not { } data)
        {
            return;
        }

        var evidence = await HttpContext.RequestServices.GetRequiredService<IVehicleEvidenceQueries>()
            .GetAsync(caseId, cancellationToken);
        var observation = evidence?.Observations.FirstOrDefault(item => item.Id == observationId);
        var registration = (data.Vehicle.Registration.Confirmed ?? data.Vehicle.Registration.Fact)?.Value;
        if (observation is null
            || !string.Equals(
                CompactRegistration(observation.Registration),
                CompactRegistration(registration),
                StringComparison.Ordinal))
        {
            return;
        }

        var offered = VehicleLookupPicks.Offered(observation);
        var heldUnit = (data.Vehicle.MileageUnit.Confirmed ?? data.Vehicle.MileageUnit.Fact)?.Value;
        var held = HeldVehicleValues(data);
        VehicleLookup = new(
            observation.Id,
            observation.Registration,
            VehicleLabels.LookupLine(observation),
            observation.Outcome is VehicleLookupOutcome.Current
                or VehicleLookupOutcome.Stale
                or VehicleLookupOutcome.Partial,
            VehicleLookupPicks.AllMatch(offered, held, heldUnit),
            LookupRows(observation, data, offered, held, heldUnit));
    }

    private static string CompactRegistration(string? value) =>
        (value ?? string.Empty).Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant();

    /// <summary>The Case's own value on each row, as it is stored.</summary>
    private Dictionary<VehicleLookupPick, string?> HeldVehicleValues(CaseDataProjection data) => new()
    {
        [VehicleLookupPick.Make] = (data.Vehicle.Make.Confirmed ?? data.Vehicle.Make.Fact)?.Value,
        [VehicleLookupPick.Model] = (data.Vehicle.Model.Confirmed ?? data.Vehicle.Model.Fact)?.Value,
        [VehicleLookupPick.Year] = (data.Vehicle.Year.Confirmed ?? data.Vehicle.Year.Fact)?.Value,
        [VehicleLookupPick.VehicleType] = Assessment?.Field(AssessmentVocabulary.VehicleType)?.Value,
        [VehicleLookupPick.EngineCc] = Assessment?.Field(AssessmentVocabulary.VehicleEngineCc)?.Value,
        [VehicleLookupPick.Fuel] = Assessment?.Field(AssessmentVocabulary.VehicleFuel)?.Value,
        [VehicleLookupPick.Colour] = Assessment?.Field(AssessmentVocabulary.VehicleColour)?.Value,
        [VehicleLookupPick.TaxExpiry] = Assessment?.Field(AssessmentVocabulary.VehicleTaxExpiry)?.Value,
        [VehicleLookupPick.MotExpiry] = Assessment?.Field(AssessmentVocabulary.VehicleMotExpiry)?.Value,
        [VehicleLookupPick.Mileage] = (data.Vehicle.Mileage.Confirmed ?? data.Vehicle.Mileage.Fact)?.Value
            .ToString(CultureInfo.InvariantCulture)
    };

    private List<VehicleLookupDialogRow> LookupRows(
        VehicleLookupObservation observation,
        CaseDataProjection data,
        IReadOnlyDictionary<VehicleLookupPick, string> offered,
        IReadOnlyDictionary<VehicleLookupPick, string?> held,
        string? heldUnit)
    {
        VehicleLookupDialogRow Row(
            VehicleLookupPick pick,
            string label,
            OperatorLabels.SourceTagWord? heldTag,
            Func<string, string> words)
        {
            var mine = held.GetValueOrDefault(pick);
            var value = offered.GetValueOrDefault(pick);
            return new(
                pick,
                label,
                string.IsNullOrWhiteSpace(mine) ? null : words(mine),
                string.IsNullOrWhiteSpace(mine) ? null : heldTag,
                value is null ? null : words(value),
                null,
                null,
                value is not null && VehicleLookupPicks.Matches(pick, value, mine, heldUnit));
        }

        VehicleLookupDialogRow Text(VehicleLookupPick pick, string label, CaseField<string> field) =>
            Row(pick, label, OperatorLabels.SourceTag((field.Confirmed ?? field.Fact)?.Source), value => value);

        VehicleLookupDialogRow Fact(VehicleLookupPick pick, string label, string path) =>
            Row(
                pick, label, OperatorLabels.SourceTag(Assessment?.Field(path)),
                value => VehicleLabels.AssessmentValue(path, value));

        var mileage = data.Vehicle.Mileage.Confirmed ?? data.Vehicle.Mileage.Fact;
        var milesWord = VehicleLabels.MileageUnitWord(VehicleMileageUnit.Miles);
        var heldMiles = mileage?.Value.ToString(CultureInfo.InvariantCulture);
        var offeredMiles = offered.GetValueOrDefault(VehicleLookupPick.Mileage);
        var kilometres = CaseOdometer.TryParseUnit(heldUnit, out var parsed) && parsed == CaseOdometerUnit.Kilometres;
        static string Figure(string value) =>
            long.Parse(value, CultureInfo.InvariantCulture).ToString("N0", CultureInfo.InvariantCulture);
        // With no figure, the row says why, as the mileage box does.
        var noFigure = offeredMiles is not null ? null
            : VehicleMileagePolicy.HasNoMotHistory(observation, observation.Registration) ? VehicleLabels.NoMotHistory
            : VehicleMileagePolicy.HasNoRecentMot(observation, observation.Registration) ? VehicleLabels.NoRecentMot
            : VehicleMileagePolicy.MotReadingsDisagree(observation, observation.Registration) is { } range
                ? VehicleLabels.MotReadingsDisagree(range)
                : null;
        var mileageRow = new VehicleLookupDialogRow(
            VehicleLookupPick.Mileage,
            VehicleLabels.Mileage,
            heldMiles is null ? null
                : $"{Figure(heldMiles)} {(kilometres ? VehicleLabels.MileageUnitWord(VehicleMileageUnit.Kilometres) : milesWord)}",
            mileage is null ? null
                : CaseVehicleMileageSourcePolicy.IsEstimated(mileage.Source)
                    ? new OperatorLabels.SourceTagWord(VehicleLabels.MileageSourceEstimated, "lookup")
                    : OperatorLabels.SourceTag(mileage.Source),
            offeredMiles is null ? null : $"{Figure(offeredMiles)} {milesWord}",
            offeredMiles is not null && observation.Estimate is { } estimate
                && !MotMileagePackage.IsExactReading(estimate.MethodKey)
                    ? new OperatorLabels.SourceTagWord(VehicleLabels.MileageSourceEstimated, "lookup")
                    : null,
            noFigure,
            offeredMiles is not null
                && VehicleLookupPicks.Matches(VehicleLookupPick.Mileage, offeredMiles, heldMiles, heldUnit));

        return
        [
            Text(VehicleLookupPick.Make, VehicleLabels.Make, data.Vehicle.Make),
            Text(VehicleLookupPick.Model, VehicleLabels.Model, data.Vehicle.Model),
            Text(VehicleLookupPick.Year, VehicleLabels.Year, data.Vehicle.Year),
            Fact(VehicleLookupPick.VehicleType, VehicleLabels.VehicleType, AssessmentVocabulary.VehicleType),
            Fact(VehicleLookupPick.EngineCc, VehicleLabels.EngineCc, AssessmentVocabulary.VehicleEngineCc),
            Fact(VehicleLookupPick.Fuel, VehicleLabels.Fuel, AssessmentVocabulary.VehicleFuel),
            Fact(VehicleLookupPick.Colour, VehicleLabels.Colour, AssessmentVocabulary.VehicleColour),
            Fact(VehicleLookupPick.TaxExpiry, VehicleLabels.TaxExpiry, AssessmentVocabulary.VehicleTaxExpiry),
            Fact(VehicleLookupPick.MotExpiry, VehicleLabels.MotExpiry, AssessmentVocabulary.VehicleMotExpiry),
            mileageRow
        ];
    }
}
