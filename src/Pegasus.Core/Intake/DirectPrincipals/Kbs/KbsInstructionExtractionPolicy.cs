using System.Text.RegularExpressions;

namespace Pegasus.Core.Intake;

public sealed partial class KbsInstructionExtractionPolicy
    : IInstructionExtractionPolicy, IInstructionDocumentProfile, IInstructionFieldRoles
{
    public const string Key = "kbs_instruction";
    public const int Version = 1;
    public const string SupportedPrincipalCode = "KBS";
    public const string DocumentProfileKeyValue = "kbs_instruction_document";
    private static readonly InstructionFieldEngine.FieldDefinition[] Definitions =
    [
        new("Claimant name", ["Our Client"], PartyRole: "claimant"),
        new("Claim reference", ["Our Ref"], CanonicalValue: value => value.Replace('‐', '-'), PartyRole: "principal", ReferenceRole: "principal"),
        new("Vehicle registration", ["Registration"], IsValidTyped: InstructionFieldEngine.IsUkRegistration, CanonicalValue: InstructionFieldEngine.NormalizeRegistration, PartyRole: "claimant"),
        new("Vehicle make", ["Our Client's Vehicle"], PartyRole: "claimant"),
        new("Vehicle model", ["Vehicle model"], IsRequired: false, PartyRole: "claimant"),
        new("Incident date", ["Date of Accident"], IsValidTyped: value => InstructionFieldEngine.ParseDate(value) is not null, CanonicalValue: InstructionFieldEngine.CanonicalDate, PartyRole: "claimant"),
        new("Inspection address", ["Vehicle location"], IsRequired: false, PartyRole: "inspection-location"),
        new("Accident circumstances", ["Accident circumstances"], IsRequired: false, PartyRole: "claimant"),
        new("Inspection contact", ["Inspection contact"], IsRequired: false, PartyRole: "inspection-contact"),
        new("Inspection email", ["Inspection email"], IsRequired: false, PartyRole: "inspection-contact"),
        new("Vehicle mileage", ["Mileage"], IsRequired: false, IsValidTyped: value => InstructionFieldEngine.ParseMileage(value) is not null, PartyRole: "claimant"),
        new("Inspection date", ["Completed inspection date"], IsRequired: false, IsValidTyped: value => InstructionFieldEngine.ParseDate(value) is not null, CanonicalValue: InstructionFieldEngine.CanonicalDate, PartyRole: "inspection"),
        new("VAT status", ["VAT status"], IsRequired: false, PartyRole: "claimant")
    ];
    private static readonly InstructionFieldEngine.LabelRegexCache Cache = new(Definitions);
    public string PrincipalCode => SupportedPrincipalCode;
    public string DocumentProfileKey => DocumentProfileKeyValue;
    public int DocumentProfileVersion => 1;
    public InstructionDocumentSignature Signature => new(InstructionDocumentSignature.InstructionRole,
        ["KNIGHTSBRIDGE", "Registration", "Our Client’s Vehicle"],
        ["Connexus Vehicle Assessors", "Exclusive Vehicle Assessors"]);
    public IReadOnlyDictionary<string, InstructionFieldRole> FieldRoles { get; } = Definitions.ToDictionary(
        item => item.Name, item => new InstructionFieldRole(item.PartyRole, item.ReferenceRole), StringComparer.Ordinal);

public InstructionExtractionResult Extract(IntakeSourceReadResult readResult, InstructionExtractionTiming timing, EstablishedPrincipalContext principalContext)
    {
        ArgumentNullException.ThrowIfNull(readResult);
        ArgumentNullException.ThrowIfNull(principalContext);
        if (readResult.Status != IntakeSourceReadStatus.Readable || readResult.IsIncomplete) throw new ArgumentException("KBS extraction requires complete readable content.", nameof(readResult));
        if (!string.Equals(principalContext.PrincipalCode, SupportedPrincipalCode, StringComparison.Ordinal)) throw new ArgumentException("The established principal is not KBS.", nameof(principalContext));
        var scoped = InstructionFields(readResult.Content).ToArray();
        var (fields, missing, extracted) = InstructionFieldEngine.ExtractFields(scoped, Definitions, Cache, timing);
        var values = fields.ToDictionary(field => field.Name, field => field.SuggestedValue, StringComparer.Ordinal);
        var draft = new InstructionDraft(SupportedPrincipalCode, InstructionFieldEngine.TypedString(values["Claimant name"], 300),
            InstructionFieldEngine.TypedString(values["Claim reference"]?.Replace('‐', '-'), 100), InstructionFieldEngine.NormalizeRegistration(values["Vehicle registration"]),
            InstructionFieldEngine.TypedString(values["Vehicle make"], 100), InstructionFieldEngine.TypedString(values["Vehicle model"], 100),
            InstructionFieldEngine.ParseMileage(values["Vehicle mileage"]), InstructionFieldEngine.TypedString(values["Accident circumstances"], 2000),
            InstructionFieldEngine.ParseDate(values["Incident date"]),
            InstructionFieldEngine.TypedString(values["Inspection address"], 1000), InstructionFieldEngine.ParseDate(values["Inspection date"]), null,
            InstructionFieldEngine.TypedString(values["VAT status"], 100), null, null);
        var evidence = new List<IntakeEvidence>(extracted) { new(IntakeEvidenceSource.Sender, IntakeEvidenceStrength.Strong, IntakeEvidenceFinding.SupportsPrincipal, "established-principal", $"Principal KBS was established by {principalContext.PolicyKey} v{principalContext.PolicyVersion}.") };
        return new(InstructionPolicyApplicability.Applicable, evidence, fields, draft, missing, Key, Version);
    }

    // A letter whose closing line falls past its own page runs on through the
    // next pages of the same PDF (#2935); a page that holds a whole letter is
    // read on its own.
    private static IEnumerable<IntakeContentFragment> InstructionFields(IReadOnlyList<IntakeContentFragment> content) =>
        content.Where(fragment => fragment.Locator is not { Kind: IntakeLocatorKind.Page })
            .Select(fragment => new[] { fragment })
            .Concat(content.Where(fragment => fragment.Locator is { Kind: IntakeLocatorKind.Page })
                .GroupBy(fragment => InstructionExtractionPolicySelector.DocumentIdentity(fragment.SourceLabel), StringComparer.Ordinal)
                .Select(pages => pages.ToArray()))
            .SelectMany(pages => Enumerable.Range(0, pages.Length).SelectMany(first => LetterFields(pages, first)));

    private static IEnumerable<IntakeContentFragment> LetterFields(IntakeContentFragment[] pages, int first)
    {
        var text = Lines(pages[first].Text);
        var dear = DearRegex().Match(text);
        if (!dear.Success) yield break;
        // The name can also head the letter; only its closing line after the
        // salutation bounds the body.
        var signature = SignatureRegex().Match(text, dear.Index + dear.Length);
        var starts = new List<(int Index, IntakeContentFragment Page)> { (0, pages[first]) };
        for (var next = first + 1; !signature.Success && next < pages.Length; next++)
        {
            var following = Lines(pages[next].Text);
            // A page with its own salutation starts another letter.
            if (DearRegex().IsMatch(following)) break;
            starts.Add((text.Length + 1, pages[next]));
            text = $"{text}\n{following}";
            signature = SignatureRegex().Match(text, dear.Index + dear.Length);
        }
        if (!signature.Success) yield break;
        var header = text[..dear.Index]; var body = text[dear.Index..signature.Index];
        // A value's source stays the page it is printed on, the first one when
        // it runs onto the next.
        IntakeContentFragment InBody(Match match, string label, string value)
        {
            var from = dear.Index + match.Groups["value"].Index;
            var to = from + match.Groups["value"].Length;
            var page = starts.FindLastIndex(start => start.Index <= from);
            return Label(
                IntakeOcrText.Across([.. starts.Skip(page).TakeWhile(start => start.Index < to).Select(start => start.Page)]),
                label,
                value);
        }
        foreach (Match match in ReferenceRegex().Matches(header)) yield return Label(pages[first], "Our Ref", ProtectLeadingHyphen(match.Groups["value"].Value));
        foreach (var (regex, label) in LineFields) foreach (Match match in regex.Matches(body)) yield return InBody(match, label, match.Groups["value"].Value);
        foreach (Match match in CircumstancesRegex().Matches(body)) yield return InBody(match, "Accident circumstances", match.Groups["value"].Value);
        foreach (Match match in LocationRegex().Matches(body)) yield return InBody(match, "Vehicle location", match.Groups["value"].Value.Trim(' ', '(', ')'));
        foreach (Match match in ContactRegex().Matches(body)) yield return InBody(match, "Inspection contact", match.Groups["value"].Value.Trim(' ', '(', ')'));
        foreach (Match match in EmailRegex().Matches(body)) yield return InBody(match, "Inspection email", match.Groups["value"].Value);
        foreach (Match match in MobileRegex().Matches(body)) yield return InBody(match, "Inspection contact", match.Groups["value"].Value);
    }
    private static readonly (Regex Regex, string Label)[] LineFields = [(ClaimantRegex(), "Our Client"), (VehicleRegex(), "Our Client's Vehicle"), (RegistrationRegex(), "Registration"), (AccidentRegex(), "Date of Accident"), (MileageRegex(), "Mileage"), (InspectionDateRegex(), "Completed inspection date"), (VatRegex(), "VAT status")];
    private static string Lines(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
    private static IntakeContentFragment Label(IntakeContentFragment origin, string label, string value) => origin with { Text = $"{label}: {Clean(value)}" };
    private static string Clean(string value) => WhitespaceRegex().Replace(value, " ").Trim();
    private static string ProtectLeadingHyphen(string value) => value.TrimStart() is { Length: > 0 } trimmed && trimmed[0] == '-' ? $"‐{trimmed[1..]}" : value;
    [GeneratedRegex(@"(?im)^\s*Dear\s+Sirs,?\s*$", RegexOptions.CultureInvariant, 100)] private static partial Regex DearRegex();
    [GeneratedRegex(@"(?im)^\s*KNIGHTSBRIDGE\s+SOLICITORS\s*$", RegexOptions.CultureInvariant, 100)] private static partial Regex SignatureRegex();
    [GeneratedRegex(@"(?im)^\s*Our\s+Ref\s*:[ \t]*(?<value>[^\r\n]+)", RegexOptions.CultureInvariant, 100)] private static partial Regex ReferenceRegex();
    [GeneratedRegex(@"(?im)^\s*Our\s+Client\s*:[ \t]*(?<value>[^\r\n]+)", RegexOptions.CultureInvariant, 100)] private static partial Regex ClaimantRegex();
    [GeneratedRegex(@"(?im)^\s*Our\s+Client['‘’]s\s+Vehicle\s*:[ \t]*(?<value>[^\r\n]+)", RegexOptions.CultureInvariant, 100)] private static partial Regex VehicleRegex();
    [GeneratedRegex(@"(?im)^\s*Registration\s*:[ \t]*(?<value>[^\r\n]+)", RegexOptions.CultureInvariant, 100)] private static partial Regex RegistrationRegex();
    [GeneratedRegex(@"(?im)^\s*Date\s+of\s+Accident\s*:[ \t]*(?<value>[^\r\n]+)", RegexOptions.CultureInvariant, 100)] private static partial Regex AccidentRegex();
    [GeneratedRegex(@"(?ims)The\s+circumstances\s+of\s+the\s+accident\s+are\s+that\s*:?[ \t]*(?<value>.+?)(?=\s+As\s+a\s+result\s+of\s+the\s+collision)", RegexOptions.CultureInvariant, 100)] private static partial Regex CircumstancesRegex();
    [GeneratedRegex(@"(?ims)The\s+vehicle\s+is\s+currently\s+located\s+at\s*:[ \t]*(?<value>.+?)(?=\n\s*Please\s+contact)", RegexOptions.CultureInvariant, 100)] private static partial Regex LocationRegex();
    [GeneratedRegex(@"(?ims)Please\s+contact\s+the\s+following\s+number\s+to\s+arrange\s+inspection\s*:[ \t]*(?:\n\s*)?(?<value>\(?[+\d][+\d ()-]+\)?)", RegexOptions.CultureInvariant, 100)] private static partial Regex ContactRegex();
    [GeneratedRegex(@"(?im)^\s*Email\s*:[ \t]*(?<value>\S+)", RegexOptions.CultureInvariant, 100)] private static partial Regex EmailRegex();
    [GeneratedRegex(@"(?im)^\s*Mobile\s*:[ \t]*(?<value>[^\r\n]+)", RegexOptions.CultureInvariant, 100)] private static partial Regex MobileRegex();
    [GeneratedRegex(@"(?im)^\s*Mileage\s*:[ \t]*(?<value>[^\r\n]+)", RegexOptions.CultureInvariant, 100)] private static partial Regex MileageRegex();
    [GeneratedRegex(@"(?im)^\s*(?:Completed|Appointed)\s+Inspection\s+Date\s*:[ \t]*(?<value>[^\r\n]+)", RegexOptions.CultureInvariant, 100)] private static partial Regex InspectionDateRegex();
    [GeneratedRegex(@"(?im)^\s*VAT\s+(?:status|registered)\s*:[ \t]*(?<value>[^\r\n]+)", RegexOptions.CultureInvariant, 100)] private static partial Regex VatRegex();
    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant, 100)] private static partial Regex WhitespaceRegex();
}
