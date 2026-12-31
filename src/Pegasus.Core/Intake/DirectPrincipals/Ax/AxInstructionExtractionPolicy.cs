using System.Text.RegularExpressions;

namespace Pegasus.Core.Intake;

/// <summary>
/// Reads AX engineer instructions without treating repairer facts as the
/// claimant's. The letter's "Inspection &amp; Report Due on" date is both the
/// date the report carries and the instruction's inspection date.
/// </summary>
public sealed class AxInstructionExtractionPolicy
    : IInstructionExtractionPolicy, IInstructionDocumentProfile, IInstructionFieldRoles
{
    public const string Key = "ax_instruction";
    public const int Version = 3;
    public const string SupportedPrincipalCode = "AX";
    public const string DocumentProfileKeyValue = "ax_instruction_document";
    public const int DocumentProfileVersionValue = 1;

    private const string ReportDateField = "Report date";
    private const string InspectionDateField = "Inspection date";
    private const string InspectionDateLabel = "Completed inspection date";
    private const string RepairerAddressField = "Repairer address";
    private const string RepairerTelephoneField = "Repairer telephone";
    private const char ProtectedNarrativeHyphen = '\u2011';

    private static readonly InstructionFieldEngine.FieldDefinition[] Definitions =
    [
        new("Claimant name", ["Name"], PartyRole: "claimant"),
        new("Claim reference", ["AX Reference"], PartyRole: "principal", ReferenceRole: "principal"),
        new("Vehicle registration", ["VRM"], IsValidTyped: InstructionFieldEngine.IsUkRegistration,
            CanonicalValue: InstructionFieldEngine.NormalizeRegistration, PartyRole: "claimant"),
        new("Vehicle make", ["Vehicle"], AcceptsValue: InstructionFieldEngine.IsPlausibleVehicleMakeModel,
            GuardedPrefixes: ["his"], PartyRole: "claimant"),
        new("Vehicle model", ["Model"], IsRequired: false,
            AcceptsValue: InstructionFieldEngine.IsPlausibleVehicleMakeModel, PartyRole: "claimant"),
        new("Incident date", ["Accident Date"], IsValidTyped: value => InstructionFieldEngine.ParseDate(value) is not null,
            CanonicalValue: InstructionFieldEngine.CanonicalDate, PartyRole: "claimant"),
        new("Inspection address", ["Inspection Location"], IsRequired: false, PartyRole: "instruction"),
        new(
            "Accident circumstances",
            ["Accident circumstances"],
            IsRequired: false,
            PartyRole: "claimant",
            PrefersLatestFragment: true,
            CanonicalValue: RestoreNarrativeHyphens),
        new("VAT status", ["VAT Registered"], IsRequired: false, PartyRole: "claimant"),
        new("Repairer name", ["Repairer name"], IsRequired: false, PartyRole: "repairer"),
        new(RepairerAddressField, [RepairerAddressField], IsRequired: false, PartyRole: "repairer"),
        new(RepairerTelephoneField, [RepairerTelephoneField], IsRequired: false, PartyRole: "repairer"),
        new(ReportDateField, [ReportDateField], IsRequired: false, PartyRole: "deadline"),
        new(InspectionDateField, [InspectionDateLabel], IsRequired: false,
            IsValidTyped: value => InstructionFieldEngine.ParseDate(value) is not null,
            CanonicalValue: InstructionFieldEngine.CanonicalDate, PartyRole: "inspection")
    ];

    private static readonly InstructionFieldEngine.LabelRegexCache Cache = new(Definitions);

    // The row labels of the recorded layout; a wrapped value never runs into one.
    private static readonly string[] RowLabels =
    [
        "Name", "Address", "Postcode", "Telephone", "VRM", "Vehicle", "Make/Model", "Accident", "Circumstances",
        "Pre Existing", "Damage", "VAT Registered", "Fault Insurer", "Repair Notes", "AX Reference",
        "Client Details", "Bodyshop Details", "Third Party Details"
    ];

    public string PrincipalCode => SupportedPrincipalCode;
    public string DocumentProfileKey => DocumentProfileKeyValue;
    public int DocumentProfileVersion => DocumentProfileVersionValue;
    public InstructionDocumentSignature Signature => new(InstructionDocumentSignature.InstructionRole,
        ["AX Reference", "VRM:", "Vehicle:"], ["Connexus Vehicle Assessors", "Exclusive Vehicle Assessors"]);
    public IReadOnlyDictionary<string, InstructionFieldRole> FieldRoles { get; } = Definitions.ToDictionary(
        definition => definition.Name,
        definition => new InstructionFieldRole(definition.PartyRole, definition.ReferenceRole), StringComparer.Ordinal);

    /// <summary>The reviewed "Inspection &amp; Report Due on" date, which AX asks the report to carry, if unambiguous and valid.</summary>
    public static DateOnly? ReportDate(IReadOnlyList<InstructionReviewField> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var field = fields.FirstOrDefault(item => string.Equals(item.Name, ReportDateField, StringComparison.Ordinal));
        return field is null || field.HasConflict ? null : InstructionFieldEngine.ParseDate(field.SuggestedValue);
    }

    public InstructionExtractionResult Extract(IntakeSourceReadResult readResult, InstructionExtractionTiming timing,
        EstablishedPrincipalContext principalContext)
    {
        ArgumentNullException.ThrowIfNull(readResult);
        ArgumentNullException.ThrowIfNull(principalContext);
        if (readResult.Status != IntakeSourceReadStatus.Readable || readResult.IsIncomplete)
            throw new ArgumentException("AX extraction requires complete readable content.", nameof(readResult));
        if (!string.Equals(principalContext.PrincipalCode, SupportedPrincipalCode, StringComparison.Ordinal))
            throw new ArgumentException("The established principal is not AX.", nameof(principalContext));

        var scoped = readResult.Content.SelectMany(Scope).ToArray();
        var (extractedFields, missing, fieldEvidence) = InstructionFieldEngine.ExtractFields(
            scoped,
            Definitions,
            Cache,
            timing);
        var fields = extractedFields.Select(RestoreNarrativeHyphens).ToArray();
        var values = fields.ToDictionary(field => field.Name, field => field.SuggestedValue, StringComparer.Ordinal);
        var draft = new InstructionDraft(SupportedPrincipalCode,
            InstructionFieldEngine.TypedString(values["Claimant name"], 300),
            InstructionFieldEngine.TypedString(values["Claim reference"], 100),
            InstructionFieldEngine.NormalizeRegistration(values["Vehicle registration"]),
            InstructionFieldEngine.TypedString(values["Vehicle make"], 100), null, null,
            InstructionFieldEngine.TypedString(values["Accident circumstances"], 2000),
            InstructionFieldEngine.ParseDate(values["Incident date"]),
            InstructionFieldEngine.TypedString(values["Inspection address"], 1000),
            InstructionFieldEngine.ParseDate(values[InspectionDateField]), null,
            InstructionFieldEngine.TypedString(values["VAT status"], 100), null, null);
        var evidence = new List<IntakeEvidence>(fieldEvidence)
        {
            new(IntakeEvidenceSource.Sender, IntakeEvidenceStrength.Strong, IntakeEvidenceFinding.SupportsPrincipal,
                "established-principal", $"Principal AX was established by {principalContext.PolicyKey} v{principalContext.PolicyVersion}.")
        };
        return new(InstructionPolicyApplicability.Applicable, evidence, fields, draft, missing, Key, Version);
    }

    private static IEnumerable<IntakeContentFragment> Scope(IntakeContentFragment fragment)
    {
        var text = fragment.Text.Replace("\r\n", "\n", StringComparison.Ordinal);
        var client = text.IndexOf("Client Details", StringComparison.OrdinalIgnoreCase);
        if (client < 0) yield break;
        var bodyshop = text.IndexOf("Bodyshop Details", StringComparison.OrdinalIgnoreCase);
        var thirdParty = text.IndexOf("Third Party Details", StringComparison.OrdinalIgnoreCase);
        var clientEnd = NextSection(text.Length, client, bodyshop, thirdParty);
        var header = text[..client];
        // The letter prints "Inspection & Report Due on" beside the reference. A PDF's
        // text gives that line above Client Details or beneath it, so the whole
        // document is searched for it.
        var reportDue = text.Split('\n').FirstOrDefault(line => line.Contains("Report Due on", StringComparison.OrdinalIgnoreCase));
        yield return fragment with { Text = text[client..clientEnd] };
        yield return fragment with { Text = $"AX Reference: {WrappedValueAfter(header, "AX Reference", endsAtRightColumn: true)}" };
        if (reportDue is not null && DateToken(reportDue) is { } reportDate)
        {
            // One printed date is the day the inspection and the report are both due.
            yield return fragment with { Text = $"{ReportDateField}: {reportDate}" };
            yield return fragment with { Text = $"{InspectionDateLabel}: {reportDate}" };
        }
        if (Circumstances(text[client..clientEnd]) is { } circumstances)
            yield return fragment with
            {
                // A narrative separator such as "vehicle - Third Party" is not
                // a field label. Protect it only in this synthesized fragment so
                // the shared flattened-label boundary cannot cut the sentence.
                Text = $"Accident circumstances: {ProtectNarrativeHyphens(circumstances)}"
            };
        if (bodyshop >= 0)
        {
            var end = NextSection(text.Length, bodyshop, client, thirdParty);
            var block = text[bodyshop..end];
            yield return fragment with { Text = $"Repairer name: {WrappedValueAfter(block, "Name")}" };
            var address = Address(block);
            if (address is not null)
                yield return fragment with { Text = $"{RepairerAddressField}: {address}" };
            var telephone = WrappedValueAfter(block, "Telephone");
            if (telephone.Length > 0)
                yield return fragment with { Text = $"{RepairerTelephoneField}: {telephone}" };
        }
    }

    private static int NextSection(int fallback, int after, params int[] candidates) =>
        candidates.Where(candidate => candidate > after).DefaultIfEmpty(fallback).Min();

    private static string FirstColumnValueAfter(string text, string label)
    {
        var index = text.IndexOf(label, StringComparison.OrdinalIgnoreCase);
        if (index < 0) return string.Empty;
        var value = text[(index + label.Length)..].TrimStart(' ', '\t', ':');
        return Regex.Split(value.Split('\n')[0], @"\s{2,}", RegexOptions.CultureInvariant)[0].Trim();
    }

    // FirstColumnValueAfter plus the lines the value wrapped onto, joined by one space. The join ends at a blank
    // line or a row label; for the header reference it also ends at a line printed to the right of the value,
    // which is the page's right-hand column. Name and Telephone join contiguous lines only.
    private static string WrappedValueAfter(string text, string label, bool endsAtRightColumn = false)
    {
        var value = FirstColumnValueAfter(text, label);
        if (value.Length == 0) return value;
        var labelAt = text.IndexOf(label, StringComparison.OrdinalIgnoreCase);
        var lineStart = text.LastIndexOf('\n', labelAt) + 1;
        var lines = text[lineStart..].Split('\n');
        var valueColumn = lines[0].IndexOf(value, labelAt - lineStart + label.Length, StringComparison.Ordinal);
        List<string> parts = [value];
        foreach (var line in lines.Skip(1))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0
                || RowLabels.Any(rowLabel => trimmed.StartsWith(rowLabel, StringComparison.OrdinalIgnoreCase))
                || (endsAtRightColumn && line.Length - line.TrimStart().Length > valueColumn)) break;
            parts.Add(trimmed);
        }
        return string.Join(' ', parts);
    }

    private static string? Circumstances(string clientBlock)
    {
        var lines = clientBlock.Split('\n', StringSplitOptions.TrimEntries);
        var start = Array.FindIndex(lines, line => line.StartsWith("Accident", StringComparison.OrdinalIgnoreCase)
            && !line.StartsWith("Accident Date", StringComparison.OrdinalIgnoreCase));
        if (start < 0) return null;
        var values = new List<string>();
        for (var index = start; index < lines.Length; index++)
        {
            var line = lines[index];
            if (index > start && (line.StartsWith("Pre Existing", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("Damage", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("VAT Registered", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("Bodyshop Details", StringComparison.OrdinalIgnoreCase))) break;
            line = Regex.Replace(line, @"^(?:Accident\s*)?(?:Circumstances\s*:?)?\s*", string.Empty,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Trim();
            if (line.Length > 0) values.Add(line);
        }
        return values.Count == 0 ? null : string.Join(' ', values);
    }

    private static string? Address(string bodyshopBlock)
    {
        var lines = bodyshopBlock.Split('\n', StringSplitOptions.TrimEntries);
        var start = Array.FindIndex(lines, line => line.StartsWith("Address", StringComparison.OrdinalIgnoreCase));
        if (start < 0) return null;
        var values = new List<string>();
        var first = FirstColumnValueAfter(lines[start], "Address");
        if (first.Length > 0) values.Add(first);
        for (var index = start + 1; index < lines.Length; index++)
        {
            var line = lines[index];
            if (line.StartsWith("Telephone", StringComparison.OrdinalIgnoreCase)) break;
            if (line.StartsWith("Postcode", StringComparison.OrdinalIgnoreCase))
            {
                var postcode = FirstColumnValueAfter(line, "Postcode");
                if (postcode.Length > 0) values.Add(postcode);
                continue;
            }
            if (line.Length > 0 && !line.EndsWith(':')) values.Add(line);
        }
        return values.Count == 0 ? null : string.Join(", ", values.Distinct(StringComparer.OrdinalIgnoreCase));
    }

    private static string? DateToken(string text) => text
        .Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries)
        .Select(token => token.Trim(':'))
        .FirstOrDefault(token => InstructionFieldEngine.ParseDate(token) is not null);

    private static string ProtectNarrativeHyphens(string value) =>
        value.Replace(" - ", $" {ProtectedNarrativeHyphen} ", StringComparison.Ordinal);

    private static string? RestoreNarrativeHyphens(string value) =>
        value.Replace(ProtectedNarrativeHyphen, '-');

    private static InstructionReviewField RestoreNarrativeHyphens(InstructionReviewField field)
    {
        if (!string.Equals(field.Name, "Accident circumstances", StringComparison.Ordinal))
            return field;

        return field with
        {
            SuggestedValue = field.SuggestedValue is null ? null : RestoreNarrativeHyphens(field.SuggestedValue),
            Candidates = field.Candidates.Select(candidate => candidate with
            {
                Value = RestoreNarrativeHyphens(candidate.Value)!,
                RawValue = candidate.RawValue is null ? null : RestoreNarrativeHyphens(candidate.RawValue)
            }).ToArray()
        };
    }
}
