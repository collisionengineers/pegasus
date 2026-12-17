using Pegasus.Core.Cases;
using Pegasus.Core.Vehicle;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Intake;

/// <summary>
/// What a definitive instruction linked to a Case that already exists fills
/// on it (operator, 17 December 2026: "case lands "not ready" but there are
/// numerous details that could/should have been extracted"): the details the
/// instruction states and the Case has empty, by the mapping Case creation
/// uses, while the Case's report has not been sent
/// (see [intake](../../../docs/product/intake.md)). A detail the Case holds,
/// extracted or typed, is never replaced, nor one whose clearing the Case
/// recorded (<see cref="Fills"/>).
/// </summary>
public static class InstructionCaseFill
{
    public const string PolicyKey = "instruction-case-fill";
    public const int PolicyVersion = 1;

    /// <summary>The Automation actor the fill records its work as.</summary>
    public const string RecorderId = "instruction-fill";

    /// <summary>The Case history event the fill records.</summary>
    public const string EventType = "instruction_filled";

    private const string HistoryPrefix = "Details filled from the instruction: ";

    /// <summary>
    /// The details a fill names, each once, by the name the Case page shows it
    /// under, in the order the line lists them. A group (<see cref="GroupOf"/>)
    /// and the mileage are one detail each.
    /// </summary>
    private static readonly (string Group, string Name)[] Details =
    [
        (CaseDataFieldNames.ClaimNumber, "Claim reference"),
        (CaseDataFieldNames.IncidentDate, "Incident date"),
        (CaseDataFieldNames.InspectionAddress, "Inspection address"),
        (CaseDataFieldNames.AccidentCircumstances, "Accident circumstances"),
        (CaseDataFieldNames.ClaimantName, "Claimant"),
        (CaseDataFieldNames.ClaimantAddress, "Claimant address"),
        (CaseDataFieldNames.ClaimantContactNumber, "Claimant contact number"),
        (CaseDataFieldNames.VatStatus, "Claimant VAT registered"),
        (CaseDataFieldNames.VehicleRegistration, "Registration"),
        (CaseDataFieldNames.VehicleMake, "Make"),
        (CaseDataFieldNames.VehicleModel, "Model"),
        (CaseDataFieldNames.VehicleDescription, "Vehicle description"),
        (CaseDataFieldNames.VehicleMileage, "Mileage"),
        (CaseDataFieldNames.ClaimSourceName, "Claim source"),
        (CaseDataFieldNames.RepairerName, "Repairer"),
        (CaseDataFieldNames.ThirdPartyInsurer, "Third party insurer")
    ];

    /// <summary>
    /// The one History line of a fill (operator, 17 December 2026: "approved
    /// wording"), naming only the details filled on that Case.
    /// </summary>
    /// <param name="filledGroups">The filled details as <see cref="GroupOf"/> names them; the mileage as <see cref="CaseDataFieldNames.VehicleMileage"/>.</param>
    public static string History(IEnumerable<string> filledGroups)
    {
        ArgumentNullException.ThrowIfNull(filledGroups);
        var named = filledGroups
            .Select(GroupOf)
            .Distinct(StringComparer.Ordinal)
            .Select(group => (Index: Array.FindIndex(Details, detail => detail.Group == group), Group: group))
            .OrderBy(item => item.Index < 0 ? int.MaxValue : item.Index)
            .Select(item => item.Index < 0 ? item.Group : Details[item.Index].Name);
        return HistoryPrefix + string.Join(", ", named);
    }

    /// <summary>
    /// An instruction naming another registration or another Principal than
    /// the Case's fills nothing on it (operator, 17 December 2026: "yes, fill
    /// nothing if reg or principal is different"). A side
    /// that is blank is no difference, so a Case with no registration yet
    /// still fills. Registrations compare by their letters and digits.
    /// </summary>
    public static bool IsForAnotherCase(
        string? instructionRegistration,
        string? caseRegistration,
        string? instructionPrincipalCode,
        string? casePrincipalCode)
    {
        var instructionVehicle = WorkMileagePolicy.NormalizeRegistration(instructionRegistration);
        var caseVehicle = WorkMileagePolicy.NormalizeRegistration(caseRegistration);
        var instructionPrincipal = EstablishedIntakePrincipal.Normalize(instructionPrincipalCode);
        var casePrincipal = EstablishedIntakePrincipal.Normalize(casePrincipalCode);
        return Differs(instructionVehicle, caseVehicle) || Differs(instructionPrincipal, casePrincipal);

        static bool Differs(string? instruction, string? held) =>
            !string.IsNullOrEmpty(instruction)
            && !string.IsNullOrEmpty(held)
            && !string.Equals(instruction, held, StringComparison.Ordinal);
    }

    /// <summary>
    /// An instruction an extraction policy read in full: it was identified as
    /// a definitive instruction and holds the draft that policy read.
    /// </summary>
    public static bool IsDefinitive(IntakeDecision decision, string? extractionPolicyKey, bool hasDraft) =>
        decision == IntakeDecision.CaseCreated && !string.IsNullOrWhiteSpace(extractionPolicyKey) && hasDraft;

    /// <summary>
    /// The Cases the fill reaches: the ones automatic filing reaches
    /// (<see cref="CaseAssociationEligibility.IsFormalCaseEligible"/>) and
    /// not archived. It applies to a link made by staff as well.
    /// </summary>
    public static bool MayFill(CaseLifecycleState state, bool archived, bool hasReportSentEvidence) =>
        !archived && CaseAssociationEligibility.IsFormalCaseEligible(state, hasReportSentEvidence);

    /// <summary>
    /// A detail fills where the Case holds neither an extracted value nor a
    /// confirmed one. A clearing the Case recorded (a confirmed empty value,
    /// as when staff empty an extracted value) keeps the detail empty; a value
    /// staff typed and then cleared with nothing behind it leaves no record,
    /// so that detail is empty and fills.
    /// </summary>
    public static bool Fills(bool hasFact, bool hasConfirmed) => !hasFact && !hasConfirmed;

    /// <summary>
    /// The Case details the fill never writes: the Inspection date, the
    /// Principal and the inspection deadline belong to the Case's creation.
    /// The mileage is offered to the mileage ladder, never written.
    /// </summary>
    public static bool IsFilled(string fieldName) => fieldName is not (
        CaseDataFieldNames.InspectionDate
        or CaseDataFieldNames.PrincipalCode
        or CaseDataFieldNames.InspectionDeadline
        or CaseDataFieldNames.VehicleMileage
        or CaseDataFieldNames.VehicleMileageUnit);

    /// <summary>
    /// The details that fill together or not at all: a Claim Source's
    /// identity and contact, a Repairer's identity, name and address, and an
    /// inspection address with its mode. A Case holding any one of a group
    /// keeps the group as it stands.
    /// </summary>
    public static string GroupOf(string fieldName) => fieldName switch
    {
        CaseDataFieldNames.ClaimSourceId
            or CaseDataFieldNames.ClaimSourceVersion
            or CaseDataFieldNames.ClaimSourceName
            or CaseDataFieldNames.ClaimSourceContactTelephone
            or CaseDataFieldNames.ClaimSourceContactEmailAddress => CaseDataFieldNames.ClaimSourceName,
        CaseDataFieldNames.RepairerId
            or CaseDataFieldNames.RepairerVersion
            or CaseDataFieldNames.RepairerName
            or CaseDataFieldNames.RepairerAddress => CaseDataFieldNames.RepairerName,
        CaseDataFieldNames.InspectionAddress
            or CaseDataFieldNames.InspectionMode => CaseDataFieldNames.InspectionAddress,
        CaseDataFieldNames.VehicleMileageUnit => CaseDataFieldNames.VehicleMileage,
        _ => fieldName
    };
}

/// <summary>
/// Fills a Case's empty details from a definitive instruction linked to it,
/// as <see cref="InstructionCaseFill"/> decides, as system work in a
/// transaction of its own. Running it again changes nothing. A failure throws,
/// so the receipt's processing retries it; the link and the filing stand.
/// </summary>
public interface IFillCaseFromInstruction
{
    Task FillAsync(Guid caseId, Guid receiptId, CancellationToken cancellationToken);
}
