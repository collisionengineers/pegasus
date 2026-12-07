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
/// <param name="PickedMileageReading">The reading a refused post picked, shown picked again.</param>
public sealed record InstructionDraftFieldsView(
    InstructionDraft? Draft,
    IReadOnlyList<InstructionReviewField> ExtractedFields,
    bool IncludePrincipalCode,
    bool IncludeInspectionAddress,
    bool OffersMileageReadings = false,
    int? PickedMileageReading = null)
{
    private const string MileageFieldName = "Vehicle mileage";

    /// <summary>
    /// The mileage readings found in the e-mail and its attachments that staff
    /// may pick, each once per document and figure, in the order they were
    /// found: a reading staff typed, a printed zero and one that is no number
    /// are not offered. A figure the document marks estimated, extrapolated or
    /// researched is offered with that word (operator, 7 December 2026); any
    /// other words after a figure leave it out. <see cref="MileageReading.Position"/> is the reading's
    /// place in the receipt's stored readings, which the server reads the
    /// figure from.
    /// </summary>
    public IReadOnlyList<MileageReading> MileageReadings
    {
        get
        {
            var mileage = MileageField;
            if (!OffersMileageReadings || mileage is null)
            {
                return [];
            }

            List<MileageReading> readings = [];
            HashSet<(IntakeEvidenceSource, string?, long)> seen = [];
            for (var position = 0; position < mileage.Candidates.Count; position++)
            {
                var candidate = mileage.Candidates[position];
                if (candidate.Source is IntakeEvidenceSource.StaffCorrection or IntakeEvidenceSource.SystemDefault
                    || DocumentMileage.ReadPrinted(candidate.Value) is not { Value: > 0 } printed
                    || !Offered(candidate, printed.Qualifier))
                {
                    continue;
                }

                var value = printed.Value;
                var unit = printed.Unit == "kilometres"
                    ? Pegasus.Core.Vehicle.VehicleMileageUnit.Kilometres
                    : Pegasus.Core.Vehicle.VehicleMileageUnit.Miles;
                var word = candidate.Source == IntakeEvidenceSource.PrincipalDeclaration
                    ? OperatorLabels.SourceTagWord.PrincipalApi.Word
                    : OperatorLabels.SourceTagWord.Extracted.Word;
                var fileName = IntakeSourceLabels.FileName(candidate.Source, candidate.SourceLabel);
                // One line per document and figure (operator, 7 December 2026).
                if (!seen.Add((candidate.Source, fileName ?? candidate.SourceLabel, value)))
                {
                    continue;
                }
                var line = CaseWorkspaceLabels.Vehicle.MileageSourceLine(word, fileName, value, unit, printed.Qualifier);
                readings.Add(new(position, line, value, CaseWorkspaceLabels.Vehicle.MileageUnitWord(unit), printed.Qualifier));
            }
            return readings;
        }
    }

    /// <summary>
    /// The reading the mileage field opened with: the one whose figure is the
    /// field's suggestion. Leaving the list on it is no pick, so the figure
    /// stays the document's. Null when the field opened blank.
    /// </summary>
    public int? OpenedMileageReading
    {
        get
        {
            // The suggestion is one of the field's readings, as the draft
            // correction finds it (EfIntakeMutationStore.ApplyDraftToReviewFields).
            var mileage = MileageField;
            var opened = mileage?.SuggestedValue is { } text
                ? mileage.Candidates.FirstOrDefault(candidate =>
                    string.Equals(candidate.Value, text, StringComparison.OrdinalIgnoreCase))
                : null;
            var suggested = opened is null ? null : InstructionDraftFields.MileageValue(opened);
            return suggested is null
                ? null
                : MileageReadings.FirstOrDefault(reading =>
                    reading.Value == suggested && reading.Qualifier == Pegasus.Core.Vehicle.MileageCandidateQualifier.Reading)?.Position;
        }
    }

    // A plain figure is offered as today. Of the figures with words after
    // them, only those the document marks estimated, extrapolated or
    // researched are offered.
    private static bool Offered(InstructionFieldCandidate candidate, Pegasus.Core.Vehicle.MileageCandidateQualifier qualifier) =>
        InstructionDraftFields.MileageValue(candidate) is not null
            ? qualifier == Pegasus.Core.Vehicle.MileageCandidateQualifier.Reading
            : qualifier is Pegasus.Core.Vehicle.MileageCandidateQualifier.Estimated
                or Pegasus.Core.Vehicle.MileageCandidateQualifier.Extrapolated
                or Pegasus.Core.Vehicle.MileageCandidateQualifier.Researched;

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
