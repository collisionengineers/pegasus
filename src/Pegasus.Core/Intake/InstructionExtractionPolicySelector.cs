namespace Pegasus.Core.Intake;

/// <summary>
/// A versioned signature by which a document says which Principal's instruction
/// it is, independently of how it arrived. Every required signal must be
/// present in the readable content and no negative signal may be; nothing else
/// takes part. There is deliberately no score, no priority, no weighting and no
/// optional-signal tie-break: the registry this is derived from
/// (<c>reference/workproviders-and-repairers/principal-identification-corpus.v1.json</c>)
/// records profiles "without numerical confidence, priority, or winner
/// selection", and a rule that ranked two matching profiles would be inventing
/// exactly that.
/// </summary>
/// <param name="DocumentRole">
/// What kind of document the signature describes — <c>instruction</c> for every
/// profile that exists today. Carried through to the recorded candidates so a
/// later profile for a different role cannot be confused with this one.
/// </param>
public sealed record InstructionDocumentSignature(
    string DocumentRole,
    IReadOnlyList<string> RequiredSignals,
    IReadOnlyList<string> NegativeSignals)
{
    /// <summary>
    /// The one document role every profile that exists today describes. Named
    /// once so the profiles, the selector's role filter and the caller cannot
    /// spell it three ways.
    /// </summary>
    public const string InstructionRole = "instruction";

    /// <summary>
    /// Titles the document must print on a line of their own. A mention of a
    /// title inside a sentence is not the document's heading.
    /// </summary>
    public IReadOnlyList<string> RequiredHeadings { get; init; } = [];

    public static void Validate(InstructionDocumentSignature signature)
    {
        ArgumentNullException.ThrowIfNull(signature);
        ArgumentException.ThrowIfNullOrWhiteSpace(signature.DocumentRole);
        ArgumentNullException.ThrowIfNull(signature.RequiredSignals);
        ArgumentNullException.ThrowIfNull(signature.NegativeSignals);
        if (signature.RequiredSignals.Count == 0)
        {
            throw new ArgumentException(
                "A document signature with no required signal would match every document.",
                nameof(signature));
        }
        if (signature.RequiredSignals.Concat(signature.NegativeSignals).Concat(signature.RequiredHeadings)
            .Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException(
                "A document signature signal must be non-empty.",
                nameof(signature));
        }
    }
}

/// <summary>
/// An extraction policy that can also be selected from a document's own
/// content. Optional: a policy without this interface is reachable only through
/// an established route, exactly as before. Implementing it is what lets
/// <see cref="AnalyzeRetainedInstruction"/> read retained material that no
/// route identified.
/// </summary>
public interface IInstructionDocumentProfile
{
    string DocumentProfileKey { get; }
    int DocumentProfileVersion { get; }
    InstructionDocumentSignature Signature { get; }

    /// <summary>
    /// The accepted template variants of THIS profile, where the registry
    /// records more than one signature for one principal - PCH's Performance
    /// and Lawshield forms. A document matches the profile only when the
    /// profile signature holds AND at least one accepted variant holds, unless
    /// an <see cref="AlternativeSignatures"/> entry supplies supported
    /// identification evidence.
    /// No variant is inferred from a logo and a variant nobody has evidenced
    /// (PCH's Everywhen) matches nothing.
    ///
    /// Two variants of ONE profile both matching is not ambiguity about which
    /// policy reads the document; it is ambiguity about which template a
    /// principal used, and it is recorded as that. A profile with no recorded
    /// variants is matched by its signature alone, exactly as before.
    /// </summary>
    IReadOnlyList<InstructionTemplateVariant> Variants => [];

    /// <summary>
    /// Additional document signatures that supply supported profile evidence
    /// when a reader projection omits a template's identifying material. They
    /// select the profile with <see cref="Signature"/> but deliberately do not
    /// name a template variant, because a matching signature is profile
    /// evidence rather than evidence of which accepted template produced the
    /// document.
    /// </summary>
    IReadOnlyList<InstructionDocumentSignature> AlternativeSignatures => [];
}

/// <summary>
/// One accepted template signature of one profile, named so the matched
/// variant can be recorded beside the candidates rather than collapsed into
/// the profile's identity.
/// </summary>
public sealed record InstructionTemplateVariant(
    string Key,
    InstructionDocumentSignature Signature);

/// <summary>
/// Which separate role each of a policy's fields belongs to. Declared by the
/// policy from its own field definitions, so the roles the intake invariants
/// keep apart - claimant, driver, repairer, third party, principal reference,
/// insurer reference - reach the recorded candidates instead of being lost
/// between the policy and the store.
/// </summary>
public interface IInstructionFieldRoles
{
    IReadOnlyDictionary<string, InstructionFieldRole> FieldRoles { get; }
}

public sealed record InstructionFieldRole(string? PartyRole, string? ReferenceRole);

public enum InstructionPolicySelectionOutcome
{
    Selected,
    NotApplicable,
    Ambiguous
}

/// <summary>
/// Exactly one of: <c>Selected</c> with the single matching policy;
/// <c>NotApplicable</c> when none matched; <c>Ambiguous</c> with EVERY matching
/// policy listed, so a member of staff sees which profiles competed rather than
/// a silently chosen winner.
/// </summary>
public sealed record InstructionPolicySelection(
    InstructionPolicySelectionOutcome Outcome,
    IInstructionExtractionPolicy? Policy,
    IReadOnlyList<IInstructionExtractionPolicy> Matches,
    IReadOnlyList<string> MatchedVariantKeys)
{
    public IReadOnlyList<IntakeContentFragment> InstructionContent { get; init; } = [];

    public static InstructionPolicySelection Selected(
        IInstructionExtractionPolicy policy,
        IReadOnlyList<string>? variantKeys = null) =>
        new(InstructionPolicySelectionOutcome.Selected, policy, [policy], variantKeys ?? []);

    public static InstructionPolicySelection NotApplicable() =>
        new(InstructionPolicySelectionOutcome.NotApplicable, null, [], []);

    public static InstructionPolicySelection Ambiguous(
        IReadOnlyList<IInstructionExtractionPolicy> matches) =>
        new(InstructionPolicySelectionOutcome.Ambiguous, null, matches, []);
}

/// <summary>
/// Chooses an instruction extraction policy from what a document SAYS, never
/// from how it arrived. The pipeline's ordinary path establishes the principal
/// from an accepted mail route and then requires the extraction policy to agree
/// with it; retained material that no route identified has no such anchor, so
/// the document itself must propose the principal — and only propose it: the
/// selector allocates nothing and decides nothing beyond which policy reads the
/// document.
///
/// Every policy that declares a signature is evaluated; the first match never
/// wins by being first, and the enumeration order of the injected policies
/// cannot change the answer.
/// </summary>
public sealed class InstructionExtractionPolicySelector(
    IEnumerable<IInstructionExtractionPolicy> policies)
{
    private static readonly char[] LineBreaks = ['\n', '\f'];
    private static readonly string[] BodyPartSuffixes = [", message body", ", quoted history"];

    private readonly IEnumerable<IInstructionExtractionPolicy> policies =
        policies ?? throw new ArgumentNullException(nameof(policies));

    /// <param name="documentRole">
    /// The role of document being read - <c>instruction</c> for the one caller
    /// that exists today. A signature is matched on its role AND its signals:
    /// a profile written for a different document role is not a candidate
    /// here, however well its labels happen to read.
    /// </param>
    public InstructionPolicySelection Select(IntakeSourceReadResult readResult, string documentRole)
    {
        ArgumentNullException.ThrowIfNull(readResult);
        ArgumentException.ThrowIfNullOrWhiteSpace(documentRole);
        if (readResult.Status != IntakeSourceReadStatus.Readable)
        {
            return InstructionPolicySelection.NotApplicable();
        }

        var documents = CurrentDocuments(readResult);
        var matches = this.policies
            .Select(policy => (Policy: policy, Profile: policy as IInstructionDocumentProfile))
            .Where(entry => entry.Profile is not null
                && string.Equals(
                    entry.Profile.Signature.DocumentRole,
                    documentRole,
                    StringComparison.OrdinalIgnoreCase))
            .Select(entry => new
            {
                entry.Policy,
                Documents = documents.Select(content => new
                {
                    content.Content,
                    content.Text
                })
                .Where(document => Matches(entry.Profile!.Signature, document.Text))
                .Select(document => new
                {
                    document.Content,
                    Variants = MatchingVariants(entry.Profile!, document.Text),
                    IsAlternativeMatch = MatchesAlternative(entry.Profile!, documentRole, document.Text)
                })
                .Where(document => document.Variants is not null || document.IsAlternativeMatch)
                .ToArray()
            })
            .Where(entry => entry.Documents.Length > 0)
            .OrderBy(entry => entry.Policy.PrincipalCode, StringComparer.Ordinal)
            .ToArray();

        return matches.Length switch
        {
            0 => InstructionPolicySelection.NotApplicable(),
            1 => InstructionPolicySelection.Selected(matches[0].Policy,
                matches[0].Documents.SelectMany(document => document.Variants ?? [])
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()) with
                {
                    InstructionContent = matches[0].Documents.SelectMany(document => document.Content).ToArray()
                },
            _ => InstructionPolicySelection.Ambiguous([.. matches.Select(entry => entry.Policy)])
        };
    }

    /// <summary>
    /// Selects the PCH instruction policy for a readable mail document
    /// carrying a standalone <c>URGENT NEW INSTRUCTION (…)</c> heading with
    /// non-empty text in brackets, its two required labels and neither
    /// assessor exclusion, inferring no template variant.
    /// </summary>
    internal InstructionPolicySelection SelectProvisionalPchCandidate(IntakeSourceReadResult readResult)
    {
        ArgumentNullException.ThrowIfNull(readResult);
        if (readResult.Status != IntakeSourceReadStatus.Readable)
        {
            return InstructionPolicySelection.NotApplicable();
        }

        if (ForPrincipal(PchInstructionExtractionPolicy.SupportedPrincipalCode) is not { } pchPolicy
            || pchPolicy is not IInstructionDocumentProfile profile
            || !string.Equals(
                profile.Signature.DocumentRole,
                InstructionDocumentSignature.InstructionRole,
                StringComparison.OrdinalIgnoreCase))
        {
            return InstructionPolicySelection.NotApplicable();
        }

        var matchingDocuments = CurrentDocuments(readResult)
            .Where(document => MatchesAcceptedSenderPchHeading(profile, document.Text))
            .SelectMany(document => document.Content)
            .ToArray();
        return matchingDocuments.Length == 0
            ? InstructionPolicySelection.NotApplicable()
            : InstructionPolicySelection.Selected(pchPolicy) with
            {
                InstructionContent = matchingDocuments
            };
    }

    private static (IntakeContentFragment[] Content, string Text)[] CurrentDocuments(
        IntakeSourceReadResult readResult) =>
        PrincipalMailRoutePolicy.CurrentInstructionContent(readResult)
            .GroupBy(fragment => DocumentIdentity(fragment.SourceLabel), StringComparer.Ordinal)
            .Select(group => group.ToArray())
            .Select(content => (Content: content, Text: string.Join('\n', content.Select(fragment => fragment.Text))))
            .ToArray();

    private static bool MatchesAcceptedSenderPchHeading(
        IInstructionDocumentProfile profile,
        string text) =>
        Matches(profile.Signature, text)
        && InstructionFieldEngine.FoldApostrophes(text)
            .Split(LineBreaks)
            .Any(PchInstructionExtractionPolicy.HasUrgentNewInstructionHeading);

    /// <summary>
    /// Whether any instruction profile's own text test recognises an e-mail's
    /// whole body, forwarded and quoted text included, as its instruction.
    /// Each message's body is tested on its own. For an e-mail that matches no
    /// accepted mail route, where <see cref="Select"/> can leave the forwarded
    /// text out. It selects no policy and reads no field.
    /// </summary>
    public bool RecognisesInstructionInBody(IntakeSourceReadResult readResult)
    {
        ArgumentNullException.ThrowIfNull(readResult);
        if (readResult.Status != IntakeSourceReadStatus.Readable)
        {
            return false;
        }

        return readResult.Content
            .Where(fragment => fragment.Source == IntakeEvidenceSource.EmailBody)
            .GroupBy(fragment => MessageIdentity(fragment.SourceLabel), StringComparer.Ordinal)
            .Select(message => string.Join('\n', message.Select(fragment => fragment.Text)))
            .Any(body => this.policies.OfType<IInstructionDocumentProfile>().Any(profile =>
                string.Equals(
                    profile.Signature.DocumentRole,
                    InstructionDocumentSignature.InstructionRole,
                    StringComparison.OrdinalIgnoreCase)
                && Matches(profile.Signature, body)
                && (MatchingVariants(profile, body) is not null
                    || MatchesAlternative(profile, InstructionDocumentSignature.InstructionRole, body))));
    }

    // A reader labels the parts of one message "<message>, message body" and
    // "<message>, quoted history".
    private static string MessageIdentity(string sourceLabel)
    {
        var suffix = BodyPartSuffixes.FirstOrDefault(
            part => sourceLabel.EndsWith(part, StringComparison.Ordinal));
        return suffix is null ? sourceLabel : sourceLabel[..^suffix.Length];
    }

    private static bool MatchesAlternative(
        IInstructionDocumentProfile profile,
        string documentRole,
        string text) =>
        profile.AlternativeSignatures.Any(signature =>
            string.Equals(signature.DocumentRole, documentRole, StringComparison.OrdinalIgnoreCase)
            && Matches(signature, text));

    /// <summary>
    /// The accepted variant keys this document satisfies, or null when the
    /// profile records variants and the document satisfies none - an unproved
    /// template stays unmatched rather than borrowing its principal's identity.
    /// A profile with no recorded variants returns the empty list, which is a
    /// match.
    /// </summary>
    private static string[]? MatchingVariants(
        IInstructionDocumentProfile profile,
        string text)
    {
        if (profile.Variants.Count == 0)
        {
            return [];
        }

        var matched = profile.Variants
            .Where(variant => Matches(variant.Signature, text))
            .Select(variant => variant.Key)
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToArray();
        return matched.Length == 0 ? null : matched;
    }

    /// <summary>
    /// Signals are matched case-insensitively against the document's readable
    /// content — the labels a Principal prints vary in case between templates,
    /// and the corpus records them as printed rather than as a canonical form.
    /// Transport evidence is deliberately excluded: a sender address is route
    /// identity, which is the very thing this selection must not rely on.
    /// Typographic apostrophes in the signal and in the document are folded to
    /// the straight form first, so the form a letter prints does not decide
    /// whether it is recognised.
    /// </summary>
    private static bool Matches(InstructionDocumentSignature signature, string text)
    {
        InstructionDocumentSignature.Validate(signature);
        var folded = InstructionFieldEngine.FoldApostrophes(text);
        return signature.RequiredSignals.All(signal => ContainsSignal(folded, signal))
            && signature.RequiredHeadings.All(heading => HasHeading(folded, heading))
            && !signature.NegativeSignals.Any(signal => ContainsSignal(folded, signal));
    }

    private static bool ContainsSignal(string foldedText, string signal) =>
        foldedText.Contains(
            InstructionFieldEngine.FoldApostrophes(signal),
            StringComparison.OrdinalIgnoreCase);

    private static bool HasHeading(string foldedText, string heading) =>
        foldedText.Split(LineBreaks).Any(line => string.Equals(
            line.Trim(),
            InstructionFieldEngine.FoldApostrophes(heading),
            StringComparison.OrdinalIgnoreCase));

    public IInstructionExtractionPolicy? ForPrincipal(string principalCode) =>
        this.policies.SingleOrDefault(policy => string.Equals(
            policy.PrincipalCode, principalCode, StringComparison.Ordinal));

    internal static string DocumentIdentity(string sourceLabel)
    {
        var end = sourceLabel.Length;
        foreach (var suffix in new[] { ", page ", ", table ", ", form field " })
        {
            var index = sourceLabel.IndexOf(suffix, StringComparison.Ordinal);
            if (index >= 0)
            {
                end = Math.Min(end, index);
            }
        }
        return sourceLabel[..end];
    }
}
