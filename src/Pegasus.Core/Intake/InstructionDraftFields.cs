using System.Globalization;
using Pegasus.Core.Cases;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Intake;

/// <summary>
/// One field of an <see cref="InstructionDraft"/>, named by the label an
/// operator reads on the intake item.
/// </summary>
/// <param name="Required">The draft is not complete without it.</param>
/// <param name="IdentityCritical">It alone may withhold a reference: only the vehicle registration.</param>
/// <param name="ClaimFact">
/// It says which claim the Case is about. A Case is created without it, with
/// its instruction incomplete and the field named as missing.
/// </param>
/// <param name="StaffKeyed">A staff correction states it, so the correction is written back to its review field.</param>
public sealed record InstructionDraftField(
    string Label,
    string CaseDataFieldName,
    Func<InstructionDraft, string?> Value,
    bool Required = false,
    bool IdentityCritical = false,
    bool StaffKeyed = false,
    bool ClaimFact = false)
{
    public string CaseLabel => CaseDataFieldName switch
    {
        CaseDataFieldNames.ClaimNumber => CaseWorkflowConfiguration.ClaimReferenceRequirement,
        CaseDataFieldNames.IncidentDate => CaseWorkflowConfiguration.IncidentDateRequirement,
        _ => Label
    };
}

/// <summary>
/// The instruction draft's fields in one list: their labels, the case field
/// each binds to, and the rules that read them. Completeness, the review
/// fields a declaration produces, a staff correction and the case snapshot all
/// read this list rather than spelling the labels again.
/// </summary>
public static class InstructionDraftFields
{
    /// <summary>Parses a candidate using the instruction mileage parser.</summary>
    public static long? MileageValue(InstructionFieldCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        return InstructionFieldEngine.ParseMileage(candidate.Value);
    }

    /// <summary>Whether the reviewed number matches the selected source.</summary>
    public static bool MileageMatches(InstructionFieldCandidate candidate, long? mileage)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        return mileage is not null && MileageValue(candidate) == mileage;
    }

    /// <summary>In the order an operator is asked for them.</summary>
    public static readonly IReadOnlyList<InstructionDraftField> All =
    [
        new(CaseWorkflowConfiguration.ClaimantNameRequirement, CaseDataFieldNames.ClaimantName, draft => draft.ClaimantName,
            Required: true, StaffKeyed: true, ClaimFact: true),
        new("Claim number", CaseDataFieldNames.ClaimNumber, draft => draft.ClaimNumber,
            Required: true, StaffKeyed: true, ClaimFact: true),
        new(CaseWorkflowConfiguration.VehicleRegistrationRequirement, CaseDataFieldNames.VehicleRegistration, draft => draft.VehicleRegistration,
            Required: true, IdentityCritical: true, StaffKeyed: true),
        new(CaseWorkflowConfiguration.VehicleMakeRequirement, CaseDataFieldNames.VehicleMake, draft => draft.VehicleMake,
            Required: true, StaffKeyed: true),
        new(CaseWorkflowConfiguration.VehicleModelRequirement, CaseDataFieldNames.VehicleModel, draft => draft.VehicleModel,
            Required: true, StaffKeyed: true),
        new(CaseWorkflowConfiguration.VehicleMileageRequirement, CaseDataFieldNames.VehicleMileage,
            draft => draft.VehicleMileage?.ToString(CultureInfo.InvariantCulture),
            Required: true, StaffKeyed: true),
        // Accident circumstances stay a Case field (extracted, shown, editable,
        // exported) without blocking instruction completeness or readiness.
        new("Accident circumstances", CaseDataFieldNames.AccidentCircumstances, draft => draft.AccidentCircumstances,
            StaffKeyed: true),
        new("Date of incident", CaseDataFieldNames.IncidentDate, draft => Date(draft.DateOfIncident),
            Required: true, StaffKeyed: true),
        new(CaseWorkflowConfiguration.InspectionAddressRequirement, CaseDataFieldNames.InspectionAddress, draft => draft.InspectionAddress,
            Required: true, StaffKeyed: true),
        new("Inspection date", CaseDataFieldNames.InspectionDate, draft => Date(draft.InspectionDate),
            StaffKeyed: true),
        new("Vehicle mileage unit", CaseDataFieldNames.VehicleMileageUnit, draft => draft.VehicleMileageUnit),
        new("VAT status", CaseDataFieldNames.VatStatus, draft => draft.VatStatus),
        new("Claimant address", CaseDataFieldNames.ClaimantAddress, draft => draft.ClaimantAddress),
        new("Claimant contact number", CaseDataFieldNames.ClaimantContactNumber, draft => draft.ClaimantContactNumber)
    ];

    /// <summary>
    /// The case field each review-field label binds to: every draft field's
    /// own label, and the other labels the extraction profiles print for the
    /// same facts.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> CaseDataFieldNamesByLabel =
        All.Select(field => KeyValuePair.Create(field.Label, field.CaseDataFieldName))
            .Concat(
            [
                KeyValuePair.Create(CaseWorkflowConfiguration.ClaimReferenceRequirement, CaseDataFieldNames.ClaimNumber),
                KeyValuePair.Create("Vehicle description", CaseDataFieldNames.VehicleDescription),
                KeyValuePair.Create("Vehicle make and model", CaseDataFieldNames.VehicleMake),
                KeyValuePair.Create(CaseWorkflowConfiguration.IncidentDateRequirement, CaseDataFieldNames.IncidentDate),
                KeyValuePair.Create("Claimant mobile telephone", CaseDataFieldNames.ClaimantContactNumber),
                KeyValuePair.Create("Claimant home telephone", CaseDataFieldNames.ClaimantContactNumber),
                // The repairer the instruction names. The profiles print these
                // two labels; the Case keeps the name and the address as its
                // own facts, and a name that is an active Repairer's links
                // the Case to it (EstablishedIntakeRepairer).
                KeyValuePair.Create("Repairer name", CaseDataFieldNames.RepairerName),
                KeyValuePair.Create("Repairer address", CaseDataFieldNames.RepairerAddress),
                // No draft member carries it, so the review field is the source,
                // and no staff correction states it.
                KeyValuePair.Create("Third party insurer", CaseDataFieldNames.ThirdPartyInsurer)
            ])
            .ToDictionary(StringComparer.Ordinal);

    public static string? CaseDataFieldName(string label) =>
        CaseDataFieldNamesByLabel.GetValueOrDefault(label);

    private static string? Date(DateOnly? value) =>
        value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
