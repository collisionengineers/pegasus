using System.Globalization;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Intake.ThirdPartyReports;

namespace Pegasus.Core.Vehicle;

/// <summary>
/// Where a vehicle lookup answer is allowed to land on a Case, and how the two
/// providers' descriptions of the same vehicle combine into one.
/// </summary>
/// <remarks>
/// Mileage follows its own ladder elsewhere. For
/// <see cref="CaseDataFieldNames.VehicleMake"/> and
/// <see cref="CaseDataFieldNames.VehicleModel"/>, a lookup answer fills an
/// empty field and also replaces an extracted fact read from the instruction
/// (operator, 14 December 2026: "extraction shouldn't superseded DVLA/DVSA on
/// this matter"), never a value a person recorded or cleared, an earlier
/// lookup's value, a separately filed vehicle-capture PDF's value
/// (<see cref="VehicleCaptureFill.PolicyKey"/>), or any other provenance. Year
/// fills only where empty. The facts only the lookup records
/// (<see cref="AssessmentVocabulary.LookupDerivedPaths"/>) follow each answer
/// for the registration the Case now names
/// (<see cref="DerivedAssessmentWrites"/>).
/// </remarks>
public static class VehicleLookupFillPolicy
{
    public const string PolicyKey = "vehicle-lookup-fill";
    public const int PolicyVersion = 1;

    /// <summary>
    /// The Automation actor a lookup answer records vehicle findings as, so a
    /// reader can tell a looked-up value from any other automation's.
    /// </summary>
    public const string RecorderId = "vehicle-lookup";

    /// <summary>
    /// A lookup fills a Case-data field only where the Case holds neither an
    /// extracted fact nor a confirmed value.
    /// </summary>
    public static bool Fills(bool hasFact, bool hasConfirmed) => !hasFact && !hasConfirmed;

    /// <summary>
    /// A lookup fills a Case-data field where the Case holds neither a fact nor
    /// a confirmed value. For <see cref="CaseDataFieldNames.VehicleMake"/> and
    /// <see cref="CaseDataFieldNames.VehicleModel"/>, a lookup answer also
    /// replaces an instruction-extracted fact
    /// (<see cref="CaseDataSourceKind.IntakeEvidence"/> other than a separately
    /// filed vehicle-capture PDF's <see cref="VehicleCaptureFill.PolicyKey"/>),
    /// never a value a person recorded or cleared, an earlier lookup's value, or
    /// any other non-extraction provenance (operator, 14 December 2026:
    /// "extraction shouldn't superseded DVLA/DVSA on this matter").
    /// </summary>
    public static bool Fills(
        string fieldName,
        CaseDataSourceKind? factSource,
        bool hasConfirmed,
        string? factPolicyKey = null) =>
        !hasConfirmed
        && (factSource is null
            || (factSource == CaseDataSourceKind.IntakeEvidence
                && !string.Equals(factPolicyKey, VehicleCaptureFill.PolicyKey, StringComparison.Ordinal)
                && fieldName is CaseDataFieldNames.VehicleMake or CaseDataFieldNames.VehicleModel));

    /// <summary>
    /// DVLA answers first for every member, and DVSA fills each one DVLA left
    /// empty. DVLA's model is taken when it ever returns one; in practice VES
    /// never does, so the model comes from DVSA — which is why every
    /// production lookup held a null model until the MOT History vehicle
    /// object was read as well. Null when
    /// neither provider described the vehicle, and null when the merge would
    /// describe nothing: an all-null record is no evidence, and a blank member
    /// would fail <see cref="VehicleLookupResult.EnsureValidFor"/>. Colour is
    /// DVLA's, else DVSA's primary colour; the tax due date is DVLA's (DVSA
    /// supplies none).
    /// </summary>
    public static VehicleDetails? Merge(VehicleDetails? dvla, VehicleDetails? dvsa)
    {
        if (dvla is null && dvsa is null)
        {
            return null;
        }

        var merged = new VehicleDetails(
            Text(dvla?.Make) ?? Text(dvsa?.Make),
            Text(dvla?.Model) ?? Text(dvsa?.Model),
            Positive(dvla?.ManufactureYear) ?? Positive(dvsa?.ManufactureYear),
            Positive(dvla?.EngineCapacityCc) ?? Positive(dvsa?.EngineCapacityCc),
            Text(dvla?.FuelType) ?? Text(dvsa?.FuelType),
            Text(dvla?.TypeApproval) ?? Text(dvsa?.TypeApproval),
            Text(dvla?.Wheelplan) ?? Text(dvsa?.Wheelplan),
            Positive(dvla?.RevenueWeightKg) ?? Positive(dvsa?.RevenueWeightKg),
            Text(dvla?.Colour) ?? Text(dvsa?.Colour),
            dvla?.TaxDueDate ?? dvsa?.TaxDueDate);

        return merged is
        {
            Make: null,
            Model: null,
            ManufactureYear: null,
            EngineCapacityCc: null,
            FuelType: null,
            TypeApproval: null,
            Wheelplan: null,
            RevenueWeightKg: null,
            Colour: null,
            TaxDueDate: null
        }
            ? null
            : merged;
    }

    /// <summary>
    /// What one answer sets on the facts only the lookup records
    /// (<see cref="AssessmentVocabulary.LookupDerivedPaths"/>), keyed by path, each
    /// in the vocabulary's canonical form (operator, 24 September 2026). A fact the
    /// answer carries is its value. A complete answer, where each provider either
    /// described the vehicle or said it holds no such vehicle, maps a fact it does
    /// not carry to null, which clears the earlier value: the vehicle as now
    /// described has none. A provider's not-found beside the other's description
    /// (<see cref="VehicleLookupFailure.DvlaNotFound"/>,
    /// <see cref="VehicleLookupFailure.DvsaNotFound"/>) is such a definite reply,
    /// reported only when no provider failed. An answer with a failed provider
    /// omits what it does not carry, so a failed provider's silence never erases
    /// an earlier answer. A provider value the vocabulary cannot hold is not
    /// carried.
    /// </summary>
    public static IReadOnlyDictionary<string, string?> DerivedAssessmentWrites(VehicleLookupResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var vehicle = result.Vehicle;
        var complete = result.Failure is null
            or { Code: VehicleLookupFailure.DvlaNotFound or VehicleLookupFailure.DvsaNotFound };
        var writes = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var path in AssessmentVocabulary.LookupDerivedPaths)
        {
            var value = Carried(path, path switch
            {
                AssessmentVocabulary.VehicleEngineCc => vehicle?.EngineCapacityCc?.ToString(CultureInfo.InvariantCulture),
                AssessmentVocabulary.VehicleFuel => vehicle?.FuelType,
                AssessmentVocabulary.VehicleColour => vehicle?.Colour,
                AssessmentVocabulary.VehicleTaxExpiry => IsoDate(vehicle?.TaxDueDate),
                AssessmentVocabulary.VehicleMotExpiry => IsoDate(VehicleMotExpiryPolicy.Latest(result.MotTests)),
                _ => throw new InvalidOperationException($"The vehicle lookup derives no value for '{path}'.")
            });
            if (value is not null || complete)
            {
                writes[path] = value;
            }
        }

        return writes;
    }

    // The vocabulary owns the canonical form; a provider value it refuses (too
    // long, control characters, 0001-01-01) is not carried.
    private static string? Carried(string path, string? raw)
    {
        if (raw is null)
        {
            return null;
        }

        try
        {
            return AssessmentPolicy.NormalizeFieldValue(path, raw);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static string? IsoDate(DateOnly? value) =>
        value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>A provider's text, with an empty or blank value read as absent.</summary>
    private static string? Text(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>A provider's count, with a zero or negative value read as absent.</summary>
    private static int? Positive(int? value) => value is > 0 ? value : null;
}
