using Pegasus.Core.Vehicle;

namespace Pegasus.Core.Intake;

/// <summary>One reading of an intake's "Vehicle mileage" field that staff may pick.</summary>
/// <param name="Position">The reading's place in the field's stored candidates.</param>
/// <param name="Candidate">The stored reading.</param>
/// <param name="Value">The figure printed.</param>
/// <param name="Unit">Its unit; a figure printed without one is miles.</param>
/// <param name="Qualifier">A reading, or the document's word for a figure it did not read.</param>
/// <param name="Document">The receipt asset it was read from; null when it came from no file.</param>
public sealed record IntakeMileageReading(
    int Position,
    InstructionFieldCandidate Candidate,
    long Value,
    VehicleMileageUnit Unit,
    MileageCandidateQualifier Qualifier,
    IntakeAssetRecord? Document);

/// <summary>
/// The readings offered, and for each stored position offered or folded into
/// an earlier line of the same document, figure and unit, the line's position.
/// </summary>
public sealed record IntakeMileageReadingList(
    IReadOnlyList<IntakeMileageReading> Readings,
    IReadOnlyDictionary<int, int> Lines)
{
    /// <summary>The line a stored position belongs to, or null when it is not offered.</summary>
    public IntakeMileageReading? LineOf(int position) =>
        Lines.TryGetValue(position, out var line) ? Readings.FirstOrDefault(item => item.Position == line) : null;
}

/// <summary>
/// The mileage readings an intake offers on Create Case (operator, 7 December
/// 2026: the list offers the readings plus Custom; readings not used are
/// stored on the Case, listed, and never fill). One rule for the screen, the
/// server's check of a pick and the readings a new Case keeps.
/// </summary>
/// <remarks>
/// A figure is offered when the report mileage-line rule
/// (<see cref="DocumentMileage.ReadPrinted"/>) reads it as a reading (nothing,
/// "Viewed" or "Provided by" after it) or as one the document marks
/// estimated, extrapolated or researched. A reading staff typed, a default, a
/// zero and any other words after a figure are not offered. One line per
/// document, figure and unit: the document is the receipt's asset
/// (<see cref="IntakeSourceLabels.DocumentOf"/>), never its name.
/// </remarks>
public static class IntakeMileageReadings
{
    public static IntakeMileageReadingList Offered(
        IReadOnlyList<InstructionFieldCandidate> candidates,
        IReadOnlyList<IntakeAssetRecord> assets)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(assets);
        List<IntakeMileageReading> readings = [];
        Dictionary<int, int> lines = [];
        Dictionary<(IntakeEvidenceSource, Guid?, string?, long, VehicleMileageUnit), int> keys = [];
        for (var position = 0; position < candidates.Count; position++)
        {
            var candidate = candidates[position];
            if (candidate.Source is IntakeEvidenceSource.StaffCorrection or IntakeEvidenceSource.SystemDefault
                || DocumentMileage.ReadPrinted(candidate.Value) is not { Value: > 0 } printed
                || printed.Qualifier is not (MileageCandidateQualifier.Reading or MileageCandidateQualifier.Estimated
                    or MileageCandidateQualifier.Extrapolated or MileageCandidateQualifier.Researched))
            {
                continue;
            }

            var unit = printed.Unit == "kilometres" ? VehicleMileageUnit.Kilometres : VehicleMileageUnit.Miles;
            var document = IntakeSourceLabels.DocumentOf(assets, candidate.Source, candidate.SourceLabel);
            var key = (candidate.Source, document?.Id, document is null ? candidate.SourceLabel : null, printed.Value, unit);
            if (keys.TryGetValue(key, out var earlier))
            {
                lines[position] = earlier;
                continue;
            }

            keys[key] = position;
            lines[position] = position;
            readings.Add(new(position, candidate, printed.Value, unit, printed.Qualifier, document));
        }

        return new(readings, lines);
    }

    /// <summary>
    /// The stored position the field's suggestion stands on, found as the
    /// draft correction and the new Case's data find it: the only reading,
    /// else the first whose value is the suggested value. Null when none is.
    /// </summary>
    public static int? SuggestedPosition(InstructionReviewField field)
    {
        ArgumentNullException.ThrowIfNull(field);
        if (field.Candidates.Count == 1)
        {
            return 0;
        }

        for (var position = 0; position < field.Candidates.Count; position++)
        {
            if (string.Equals(field.Candidates[position].Value, field.SuggestedValue, StringComparison.OrdinalIgnoreCase))
            {
                return position;
            }
        }

        return null;
    }
}

/// <summary>
/// A reading a new Case keeps from its intake so staff may pick it later
/// (operator, 7 December 2026: readings not used are stored on the Case,
/// listed, and never fill).
/// </summary>
/// <param name="DataSourceKind">The case-data source kind its provenance carries.</param>
/// <param name="DataSourceLabel">"{IntakeEvidenceSource}:{reader label}", as the new Case's data writes it.</param>
/// <param name="Value">The figure printed.</param>
/// <param name="Unit">Its unit; a figure printed without one is miles.</param>
/// <param name="Qualifier">A reading, or the document's word for a figure it did not read.</param>
/// <param name="Picked">Whether staff picked it on Create Case.</param>
/// <param name="PrintedRegistration">
/// The registration this reading's own source prints beside it, judged as the
/// accepted figure's is; null when its source names none or several, or is
/// the instruction the Case's registration came from.
/// </param>
public sealed record CreationMileageReading(
    string DataSourceKind,
    string DataSourceLabel,
    long Value,
    VehicleMileageUnit Unit,
    MileageCandidateQualifier Qualifier,
    bool Picked,
    string? PrintedRegistration = null);
