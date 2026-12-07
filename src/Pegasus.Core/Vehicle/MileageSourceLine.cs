using Pegasus.Core.Cases;

namespace Pegasus.Core.Vehicle;

/// <summary>
/// One figure kept for this car that staff may pick for the Case mileage: the
/// work's current figures only, one line per document and figure (its latest
/// read) and the latest MOT estimate, with no line for a figure staff typed,
/// a printed zero, a figure that is not a reading or one recorded for another
/// registration (operator, 7 December 2026).
/// </summary>
/// <param name="CandidateId">The candidate a pick posts; the server takes the figure from it.</param>
/// <param name="Source">The provenance a pick keeps, so the Mileage source and the report sentence follow it.</param>
/// <param name="FileName">The document's file name, or null when the figure came from no file.</param>
/// <param name="Value">The figure as recorded.</param>
/// <param name="Unit">Its unit; a figure recorded with none is in miles.</param>
/// <param name="Qualifier">
/// <see cref="MileageCandidateQualifier.Reading"/>, or the word the document
/// printed beside a figure it estimated, extrapolated or researched.
/// </param>
/// <param name="FailedMotCheck">The figure failed the check against the MOT history.</param>
/// <param name="Current">The Case mileage came from this figure.</param>
public sealed record MileageSourceLine(
    Guid CandidateId,
    CaseDataSource Source,
    string? FileName,
    long Value,
    VehicleMileageUnit Unit,
    MileageCandidateQualifier Qualifier,
    bool FailedMotCheck,
    bool Current);
