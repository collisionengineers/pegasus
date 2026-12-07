using Pegasus.Core.Intake;

namespace Pegasus.Web.Presentation;

/// <summary>
/// The editable instruction detail, and what extraction found behind each
/// value.
/// </summary>
/// <remarks>
/// Two screens ask for the same eleven values: the create screen, where a
/// person reviews or keys them while a reference is allocated, and the
/// received-item screen, where a blocked item is corrected so it has a route
/// forward. Two Web callers of one Core use case is not duplicate business
/// implementation — <see cref="ResolveIntake"/> owns the rule either way — but
/// a second copy of this markup would be a second place to forget a field. So
/// the markup lives once, in <c>_InstructionDraftFields.cshtml</c>, and this
/// says what to render.
///
/// The input names are the property names of the create screen's bound fields.
/// Handler-parameter binding is case-insensitive, so the same markup posts
/// correctly into the received-item screen's correction handler.
/// </remarks>
/// <param name="Draft">
/// The values to prefill. Every member may be null: a source that yielded no
/// text at all renders the same form, empty, for a person to key.
/// </param>
/// <param name="ExtractedFields">
/// What extraction proposed, which gives each value it found the Extracted
/// tag. Empty for a hand-keyed item.
/// </param>
/// <param name="IncludePrincipalCode">
/// Whether to render the suggested principal here. The create screen asks for
/// the confirmed principal in its own section instead, because that is the
/// value the reference is allocated against.
/// </param>
/// <param name="IncludeInspectionAddress">
/// Whether to render the inspection address here. The create screen asks for
/// it separately, because the inspection address must be an explicit choice between the
/// address that was found and one a person states.
/// </param>
/// <param name="OffersMileageReadings">
/// Whether to offer the mileage readings found as a Mileage source list (the
/// create screen, operator, 7 December 2026).
/// </param>
/// <param name="PickedMileageReading">The reading a refused post picked, or null for Custom.</param>
/// <param name="MileageReadingPosted">Whether the page shows a refused post, whose pick stands.</param>
/// <param name="Assets">The receipt's assets, which name each reading's document.</param>
public sealed record InstructionDraftFieldsView(
    InstructionDraft? Draft,
    IReadOnlyList<InstructionReviewField> ExtractedFields,
    bool IncludePrincipalCode,
    bool IncludeInspectionAddress,
    bool OffersMileageReadings = false,
    int? PickedMileageReading = null,
    bool MileageReadingPosted = false,
    IReadOnlyList<IntakeAssetRecord>? Assets = null)
{
    private const string MileageFieldName = "Vehicle mileage";

    /// <summary>
    /// The mileage readings found in the e-mail and its attachments that staff
    /// may pick, in the order they were found, one line per document and figure
    /// (operator, 7 December 2026). A figure is offered when the report
    /// mileage-line rule reads it as a reading (nothing, "Viewed" or "Provided
    /// by" after it), or as one the document marks estimated, extrapolated or
    /// researched, which carries that word. A reading staff typed, a zero and
    /// any other words after a figure are not offered.
    /// <see cref="MileageReading.Position"/> is the reading's place in the
    /// receipt's stored readings, which the server reads the figure from.
    /// </summary>
    public IReadOnlyList<MileageReading> MileageReadings => ReadMileage().Readings;

    /// <summary>
    /// The reading the list stands on: after a post, what was posted (Custom
    /// stays Custom); on the first showing, the reading the mileage box opens
    /// with.
    /// </summary>
    public int? SelectedMileageReading => MileageReadingPosted ? PickedMileageReading : OpenedMileageReading;

    /// <summary>
    /// The reading the mileage box opens with: the one the receipt's
    /// suggestion stands on, as the draft correction finds it
    /// (<c>EfIntakeMutationStore.ApplyDraftToReviewFields</c>), while the box
    /// shows its figure. Null when the box opens blank or on another figure.
    /// </summary>
    public int? OpenedMileageReading
    {
        get
        {
            var mileage = MileageField;
            if (mileage is null || mileage.Candidates.Count == 0)
            {
                return null;
            }

            var selected = mileage.Candidates.Count == 1
                ? 0
                : mileage.Candidates.ToList().FindIndex(candidate =>
                    string.Equals(candidate.Value, mileage.SuggestedValue, StringComparison.OrdinalIgnoreCase));
            if (selected < 0
                || InstructionDraftFields.MileageValue(mileage.Candidates[selected]) is not { } figure
                || Draft?.VehicleMileage != figure)
            {
                return null;
            }

            return ReadMileage().Kept.TryGetValue(selected, out var kept) ? kept : null;
        }
    }

    /// <summary>
    /// The readings offered, and for each reading offered or folded into an
    /// earlier line of the same document and figure, the line's position.
    /// </summary>
    private (List<MileageReading> Readings, Dictionary<int, int> Kept) ReadMileage()
    {
        List<MileageReading> readings = [];
        Dictionary<int, int> kept = [];
        var mileage = MileageField;
        if (!OffersMileageReadings || mileage is null)
        {
            return (readings, kept);
        }

        Dictionary<(IntakeEvidenceSource, Guid?, string?, long, Pegasus.Core.Vehicle.VehicleMileageUnit), int> lines = [];
        IReadOnlyList<IntakeAssetRecord> assets = Assets ?? [];
        for (var position = 0; position < mileage.Candidates.Count; position++)
        {
            var candidate = mileage.Candidates[position];
            if (candidate.Source is IntakeEvidenceSource.StaffCorrection or IntakeEvidenceSource.SystemDefault
                || DocumentMileage.ReadPrinted(candidate.Value) is not { Value: > 0 } printed
                || printed.Qualifier is not (Pegasus.Core.Vehicle.MileageCandidateQualifier.Reading
                    or Pegasus.Core.Vehicle.MileageCandidateQualifier.Estimated
                    or Pegasus.Core.Vehicle.MileageCandidateQualifier.Extrapolated
                    or Pegasus.Core.Vehicle.MileageCandidateQualifier.Researched))
            {
                continue;
            }

            var unit = printed.Unit == "kilometres"
                ? Pegasus.Core.Vehicle.VehicleMileageUnit.Kilometres
                : Pegasus.Core.Vehicle.VehicleMileageUnit.Miles;
            var document = IntakeSourceLabels.DocumentOf(assets, candidate.Source, candidate.SourceLabel);
            // One line per document and figure: the document is the receipt's
            // asset, never its name, and a figure is its number and unit.
            var key = (candidate.Source, document?.Id, document is null ? candidate.SourceLabel : null, printed.Value, unit);
            if (lines.TryGetValue(key, out var earlier))
            {
                kept[position] = earlier;
                continue;
            }

            var word = candidate.Source == IntakeEvidenceSource.PrincipalDeclaration
                ? OperatorLabels.SourceTagWord.PrincipalApi.Word
                : OperatorLabels.SourceTagWord.Extracted.Word;
            var fileName = document?.FileName;
            lines[key] = position;
            kept[position] = position;
            readings.Add(new(
                position,
                CaseWorkspaceLabels.Vehicle.MileageSourceLine(word, fileName, printed.Value, unit, printed.Qualifier),
                printed.Value,
                CaseWorkspaceLabels.Vehicle.MileageUnitWord(unit),
                printed.Qualifier));
        }

        return (readings, kept);
    }

    private InstructionReviewField? MileageField =>
        ExtractedFields.FirstOrDefault(item => string.Equals(item.Name, MileageFieldName, StringComparison.Ordinal));

    /// <summary>
    /// Whether extraction offered a value for a named field, in the operator's
    /// own field names: that value carries the Extracted tag, and anything
    /// else on the screen is what a person put there and carries none (v41 U4).
    /// </summary>
    public bool IsExtracted(string fieldName) =>
        ExtractedFields.Any(field =>
            string.Equals(field.Name, fieldName, StringComparison.Ordinal) && field.Candidates.Count > 0);
}

/// <summary>One reading on the create screen's Mileage source list.</summary>
/// <param name="Position">The reading's place in the receipt's stored readings.</param>
/// <param name="Line">The line as the list shows it.</param>
/// <param name="Value">The figure, put in the mileage box when it is picked.</param>
/// <param name="Unit">Its unit word.</param>
/// <param name="Qualifier">A reading, or the document's word for a figure it did not read.</param>
public sealed record MileageReading(
    int Position, string Line, long Value, string Unit, Pegasus.Core.Vehicle.MileageCandidateQualifier Qualifier);
