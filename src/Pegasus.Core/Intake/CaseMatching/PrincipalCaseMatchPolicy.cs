using System.Text.RegularExpressions;

namespace Pegasus.Core.Intake;

/// <summary>
/// Principal-scoped match keys reuse the registered role-labelled extractor and
/// retain full non-QDOS references. Read and Case-index writes share normalization.
/// QDOS retains its case-match grammar (operator-accepted predicates,
/// decision 2026-08-03). Extraction is label-anchored with a required separator — free
/// text is never scraped, which is what excludes the predecessor's false registrations
/// (AND2 from an office-address footer, OCTOBER, postcode outward codes). The durable
/// claim identity is the NNNNN/N tail, so 'ABC/DEF/12345/1' and a bare '12345/1' hit
/// the same claim; qdoslaw.co.uk references keep their own letters-only grammar under
/// the same Principal. Only the client vehicle is a key: TP-prefixed labels are skipped,
/// which keeps two claimants from one accident apart. A value OCR was unsure of is
/// no key (<see cref="IntakeOcrText.IsSure"/>), and one that differs from the
/// value read surely leaves no key.
/// </summary>
public sealed partial class PrincipalCaseMatchPolicy(
    IInstructionExtractionPolicy extractionPolicy) : IPrincipalCaseMatchPolicy
{
    public const string Key = "principal_case_match";
    public const int Version = 1;

    public string PrincipalCode => extractionPolicy.PrincipalCode;
    public string PolicyKey => Key;
    public int PolicyVersion => Version;

    public CaseMatchKeys ExtractMatchKeys(IntakeSourceReadResult readResult)
    {
        ArgumentNullException.ThrowIfNull(readResult);
        if (PrincipalCode != QdosInstructionExtractionPolicy.SupportedPrincipalCode)
        {
            var result = extractionPolicy.Extract(readResult, new(DateTimeOffset.UnixEpoch),
                new(PrincipalCode, Key, Version));
            var draft = result.InstructionDraft;
            if (draft is null)
            {
                return new(null, null, null, null, null);
            }
            var derived = DeriveIndexKeys(new(draft.ClaimNumber,
                draft.VehicleRegistration, draft.ClaimantName, draft.DateOfIncident));
            return new(derived.DurableClaimToken, derived.NormalizedVrm,
                derived.NormalizedSurname, derived.NormalizedFirstInitial, derived.IncidentDate);
        }
        var subject = readResult.TransportEvidence
            .FirstOrDefault(item => item.Source == IntakeEvidenceSource.Subject)?.Value ?? string.Empty;
        var texts = readResult.Content
            .Where(fragment =>
                fragment.Source is IntakeEvidenceSource.EmailBody
                    or IntakeEvidenceSource.DocumentContent
                    or IntakeEvidenceSource.PdfContent)
            .Select(fragment => (fragment.Text, fragment.Locator))
            .Prepend<(string Text, IntakeSourceLocator? Locator)>((subject, null))
            .ToArray();

        var claims = Labelled(ClaimLabelRegex());
        var registrations = Labelled(VrmLabelRegex());
        var claimants = Labelled(NameLabelRegex());
        var incidentDates = Labelled(DateLabelRegex());

        var claimToken = Undisputed(
            SingleDistinct([
                .. claims.Sure.Select(NormalizeClaimReference).OfType<string>(),
                .. BareClaimTokenRegex().Matches(subject)
                    .Select(match => WhitespaceRegex().Replace(match.Value, string.Empty))
            ]),
            claims.Unsure,
            NormalizeClaimReference);
        var vrm = Undisputed(
            SingleDistinct([.. registrations.Sure.Select(NormalizeVrm).OfType<string>()]),
            registrations.Unsure,
            NormalizeVrm);
        var name = Undisputed(
            SingleDistinctName([.. claimants.Sure.Select(NormalizeName).OfType<(string, string)>()]),
            claimants.Unsure,
            NormalizeName);
        var date = Undisputed(
            SingleDistinctDate([
                .. incidentDates.Sure.Select(value => InstructionFieldEngine.ParseDate(value.Trim())).OfType<DateOnly>(),
                .. SubjectIncidentDateRegex().Matches(subject)
                    .Select(match => InstructionFieldEngine.ParseDate(match.Groups["value"].Value))
                    .OfType<DateOnly>()
            ]),
            incidentDates.Unsure,
            value => InstructionFieldEngine.ParseDate(value.Trim()));
        return new(
            claimToken,
            vrm,
            name?.Surname,
            name?.Initial,
            date);

        // The values printed beside this label, apart from a third party's.
        (string[] Sure, string[] Unsure) Labelled(Regex label)
        {
            var readings = texts
                .SelectMany(item => label.Matches(item.Text)
                    .Where(match => !match.Groups["tp"].Success)
                    .Select(match => match.Groups["value"].Value)
                    .Select(value => (Value: value, IsSure: IntakeOcrText.IsSure(item.Locator, value))))
                .ToLookup(reading => reading.IsSure, reading => reading.Value);
            return ([.. readings[true]], [.. readings[false]]);
        }
    }

    /// <summary>
    /// The key, unless a reading OCR was unsure of gives anything else: the two
    /// readings are then two values, and two values are no key. Words that make
    /// no key and hold no digit ("Please quote") are no second value; with a
    /// digit they may be a misread one ("l2345/7").
    /// </summary>
    private static T? Undisputed<T>(T? key, IEnumerable<string> unsure, Func<string, T?> normalize) =>
        unsure.All(printed => normalize(printed) is { } reading
            ? EqualityComparer<T?>.Default.Equals(reading, key)
            : !printed.Any(char.IsAsciiDigit))
            ? key
            : default;

    public CaseMatchIndexKeys DeriveIndexKeys(CaseMatchSourceData caseData) =>
        DeriveIndexKeys(PrincipalCode, caseData);

    /// <summary>
    /// The index keys for <paramref name="principalCode"/>'s Case facts. Only
    /// QDOS has a claim-reference grammar of its own; every other Principal
    /// keeps its full reference, so the keys depend on the code alone.
    /// </summary>
    internal static CaseMatchIndexKeys DeriveIndexKeys(string principalCode, CaseMatchSourceData caseData)
    {
        ArgumentNullException.ThrowIfNull(caseData);
        var name = NormalizeName(caseData.ClaimantName ?? string.Empty);
        return new(
            principalCode == QdosInstructionExtractionPolicy.SupportedPrincipalCode
                ? NormalizeClaimReference(caseData.ClaimNumber ?? string.Empty)
                : NormalizeFullReference(caseData.ClaimNumber),
            NormalizeVrm(caseData.VehicleRegistration ?? string.Empty),
            name?.Surname,
            name?.Initial,
            caseData.IncidentDate);
    }

    private static string? NormalizeFullReference(string? value)
    {
        var reference = value?.Trim().ToUpperInvariant();
        return string.IsNullOrEmpty(reference) || reference.Length > 100 ? null : reference;
    }

    internal static string? NormalizeClaimReference(string value)
    {
        var trimmed = CompactWhitespace(CutAtDashSegment(value).Trim().Trim('.', ',', ';', ')', '('));
        if (trimmed.Length == 0)
        {
            return null;
        }

        var token = ClaimTokenRegex().Match(trimmed);
        if (token.Success)
        {
            return WhitespaceRegex().Replace(token.Groups["token"].Value, string.Empty);
        }

        var compact = WhitespaceRegex().Replace(trimmed, string.Empty).ToUpperInvariant();
        return QdosLawReferenceRegex().IsMatch(compact) ? compact : null;
    }

    internal static string? NormalizeVrm(string value)
    {
        var compact = VrmCompactionRegex()
            .Replace(value.Trim(), string.Empty)
            .ToUpperInvariant();
        return compact.Length is >= 5 and <= 10
            && compact.All(char.IsAsciiLetterOrDigit)
            && compact.Any(char.IsAsciiDigit)
            && compact.Any(char.IsAsciiLetter)
            ? compact
            : null;
    }

    internal static (string Surname, string Initial)? NormalizeName(string value)
    {
        var tokens = CutAtDashSegment(value)
            .Trim()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(token => token.Trim('.', ',', ';', ':'))
            .Where(token => token.Length > 0)
            .SkipWhile(token => Titles.Contains(token, StringComparer.OrdinalIgnoreCase))
            .ToArray();
        if (tokens.Length < 2
            || !tokens.All(token => token.All(character =>
                char.IsAsciiLetter(character) || character is '-' or '\'')))
        {
            return null;
        }

        return (
            tokens[^1].ToUpperInvariant(),
            tokens[0][..1].ToUpperInvariant());
    }

    private static string? SingleDistinct(IReadOnlyList<string> values)
    {
        var distinct = values.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return distinct.Length == 1 ? distinct[0] : null;
    }

    private static (string Surname, string Initial)? SingleDistinctName(
        IReadOnlyList<(string Surname, string Initial)> values)
    {
        var distinct = values.Distinct().ToArray();
        return distinct.Length == 1 ? distinct[0] : null;
    }

    private static DateOnly? SingleDistinctDate(IReadOnlyList<DateOnly> values)
    {
        var distinct = values.Distinct().ToArray();
        return distinct.Length == 1 ? distinct[0] : null;
    }

    private static string CompactWhitespace(string value) =>
        WhitespaceRegex().Replace(value, " ").Trim();

    private static string CutAtDashSegment(string value)
    {
        var separator = value.IndexOf(" - ", StringComparison.Ordinal);
        return separator < 0 ? value : value[..separator];
    }

    private static readonly string[] Titles =
        ["Mr", "Mrs", "Ms", "Miss", "Dr", "Mx", "Master", "Mstr", "Sir", "Rev"];

    [GeneratedRegex(
        @"(?:^|[\s(])(?:Our\s+Ref(?:erence)?|Our\s+claim\s+Reference|Claim\s+(?:Number|No|Reference))\s*[:;-]\s*(?<value>[^,)\r\n]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex ClaimLabelRegex();

    [GeneratedRegex(
        @"\b\d{4,6}\s*/\s*\d{1,2}\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex BareClaimTokenRegex();

    [GeneratedRegex(
        @"\b(?<token>\d{4,6}\s*/\s*\d{1,2})\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex ClaimTokenRegex();

    [GeneratedRegex(
        @"^[A-Z]{2,5}/[A-Z]{2,5}\d{3,6}$",
        RegexOptions.CultureInvariant)]
    private static partial Regex QdosLawReferenceRegex();

    [GeneratedRegex(
        @"(?:^|[\s(])(?<tp>TP\s+)?(?:Vehicle\s+Registration|Vehicle\s+Reg|Registration|VRM)\s*[:;-]\s*(?<value>[^,)\r\n]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex VrmLabelRegex();

    [GeneratedRegex(
        @"(?:^|[\s(])(?:Claimant\s+Name|Claimant|Our\s+Client|Mutual\s+Client)\s*[:;-]\s*(?<value>[^,)\r\n]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex NameLabelRegex();

    [GeneratedRegex(
        @"(?:^|[\s(])(?:Date\s+of\s+Incident|Incident\s+Date|Accident\s+Date|Date\s+of\s+Accident)\s*[:;-]\s*(?<value>[^,)\r\n]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex DateLabelRegex();

    [GeneratedRegex(
        @"\bon\s+(?<value>\d{2}/\d{2}/\d{4})\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SubjectIncidentDateRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"[\s-]", RegexOptions.CultureInvariant)]
    private static partial Regex VrmCompactionRegex();
}
