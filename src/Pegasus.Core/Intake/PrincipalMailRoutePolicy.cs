using System.Collections.Immutable;

namespace Pegasus.Core.Intake;

/// <summary>
/// The evidenced principal mail routes: prove the Principal route from the
/// message's sender. Route identity is a
/// different fact from message-type classification and case association, which stay with
/// their own policies.
/// </summary>
public sealed class PrincipalMailRoutePolicy : IMailRoutePolicy
{
    public const string Key = "principal_mail_route";
    public const int Version = 1;

    /// <summary>
    /// Exact direct sender identities from the supplied reference and original
    /// instructions. An identity containing @ is one mailbox, never its domain.
    /// This is the one runtime list of the direct routes, also read by customer
    /// Settings; intermediaries come from the Contacts directory
    /// (<see cref="IIntermediaryRegistry"/>).
    /// </summary>
    public static readonly ImmutableDictionary<string, ImmutableArray<string>> AcceptedIdentities =
        new Dictionary<string, ImmutableArray<string>>(StringComparer.Ordinal)
        {
            ["ABRAHAMS"] = ["abrahamssolicitors.co.uk"],
            ["ALISON"] = ["alison-law.co.uk"],
            ["ALL"] = ["ac-solicitors.co.uk"],
            ["ALS"] = ["autologistic.co.uk"],
            ["AMS"] = ["amssolicitors.co.uk"],
            ["AX"] = ["ax-uk.com"],
            ["BC"] = ["bakercoleman.co.uk"],
            ["BLACK"] = ["blackstone-legal.co.uk"],
            ["CW"] = ["countrywidevehicles.com"],
            ["DFD"] = ["dfd-solicitors.co.uk"],
            ["FW"] = ["fairwaylegal.co.uk"],
            ["KBS"] = ["knightsbridgesolicitors.co.uk"],
            ["KERR"] = ["kerrbrown.co.uk"],
            ["KMR"] = ["kmrlaw.co.uk"],
            ["MATT"] = ["mattrowlandsolicitors.co.uk"],
            ["MP"] = ["montrealprestige.co.uk"],
            ["NORTHONE"] = ["northonesolicitors.co.uk"],
            ["OAK"] = ["oakwoodscotland.co.uk", "oakwoodsolicitors.co.uk"],
            ["PARKERS"] = ["parkers-solicitors.co.uk"],
            ["PCH"] = ["pch-ltd.com"],
            ["PHOUSE"] = ["parkhouseassist.com", "parkhousebodyshop.com"],
            ["PW"] = ["porterwoodlaw.co.uk"],
            ["QCL"] = ["qc-law.co.uk"],
            ["QDOS"] = ["qdosassist.co.uk", "qdoslaw.co.uk", "qdosassists.co.uk"],
            ["RC"] = ["reesclayton.co.uk"],
            ["RJS"] = ["robertjameslaw.co.uk"],
            ["RL"] = ["regentlaw.co.uk"],
            ["SBL"] = ["smartbusinesslink.com"],
            ["SS"] = ["savasandsavage.co.uk"],
            ["SWAN"] = ["swansolicitors.co.uk"],
            ["TEN"] = ["tenlegal.co.uk"],
            ["TP"] = ["taylorprice.co.uk"],
            ["ULA"] = ["united-legal.co.uk"],
            ["WIL"] = ["williamsinjurylaw.co.uk"],
            ["WLS"] = ["woodlands-solicitors.com"],
            ["YML"] = ["networkhduk@gmail.com"]
        }.ToImmutableDictionary(StringComparer.Ordinal);

    /// <summary>
    /// Current document boundaries: neither an attached e-mail nor quoted
    /// history is a current instruction.
    /// </summary>
    internal static IEnumerable<IntakeContentFragment> CurrentInstructionContent(IntakeSourceReadResult readResult) =>
        readResult.Content.Where(fragment =>
            !fragment.SourceLabel.Contains(", attached email ", StringComparison.Ordinal)
            && fragment.Locator?.MessagePart != IntakeMessagePart.QuotedHistory);

    public MailRouteEvaluationResult Evaluate(
        IntakeSourceReadResult readResult,
        InstructionPolicySelection? instruction = null,
        IntermediaryDomains? intermediaries = null)
    {
        EnsureReadable(readResult);
        intermediaries ??= IntermediaryDomains.Empty;

        var transportIdentities = TransportIdentities(readResult.TransportEvidence);
        var hasOneTransportSender = transportIdentities.Length == 1;
        var effectiveDomain = string.Empty;
        var effectiveSender = hasOneTransportSender
            && TryGetMailboxDomain(transportIdentities[0].Address, out effectiveDomain)
                ? transportIdentities[0]
                : null;
        var directMatch = effectiveSender is not null ? DirectMatch(effectiveSender.Address, effectiveDomain) : default;
        var matchedPrincipal = directMatch.Principal;
        var matchesDirectIdentity = matchedPrincipal is not null;
        var intermediaryPrincipal = instruction is { Outcome: InstructionPolicySelectionOutcome.Selected }
            ? instruction.Policy?.PrincipalCode
            : null;
        var matchesIntermediary = effectiveSender is not null
            && intermediaryPrincipal is not null
            && intermediaries.IsIntermediaryFor(effectiveSender.Address, intermediaryPrincipal);

        MailRoutePredicateResult[] predicates =
        [
            new(
                "direct.sender-exactly-one",
                hasOneTransportSender,
                hasOneTransportSender
                    ? "Exactly one consistent transport sender address was supplied."
                    : $"Expected one consistent transport sender address; found {transportIdentities.Length}."),
            new(
                "direct.principal-identity",
                matchesDirectIdentity,
                matchesDirectIdentity
                    ? $"The effective sender uses the accepted identity '{directMatch.Identity}' for '{matchedPrincipal}'."
                    : "The effective sender does not match an accepted direct principal identity."),
            new(
                "intermediary.accepted-policy",
                matchesIntermediary,
                matchesIntermediary
                    ? $"The evidenced intermediary and unique {intermediaryPrincipal} instruction profile agree."
                    : "No evidenced intermediary with an agreeing instruction profile was proved.")
        ];

        if (!hasOneTransportSender)
        {
            return Result(
                MailRouteDisposition.NeedsSorting,
                null,
                predicates,
                "Mail route evaluation requires exactly one consistent transport sender address.",
                transportIdentities,
                null);
        }

        if (effectiveSender is null)
        {
            return Result(
                MailRouteDisposition.NeedsSorting,
                null,
                predicates,
                "The transport sender address is malformed.",
                transportIdentities,
                null);
        }

        if (!matchesDirectIdentity && !matchesIntermediary)
        {
            return Result(
                MailRouteDisposition.NoMatch,
                null,
                predicates,
                "The effective sender does not match an accepted principal mail route.",
                transportIdentities,
                effectiveSender);
        }

        // A sender that is both a direct identity and an
        // intermediary is ambiguous and fails closed (operator, 16 October 2026).
        if (matchesDirectIdentity && matchesIntermediary)
        {
            return Result(
                MailRouteDisposition.NeedsSorting,
                null,
                predicates,
                "The effective sender matches both an accepted direct principal identity and an evidenced intermediary.",
                transportIdentities,
                effectiveSender);
        }

        return Result(
            MailRouteDisposition.Accepted,
            matchesDirectIdentity
                ? new(matchedPrincipal!, MailRouteKind.DirectPrincipal, matchedPrincipal!)
                : new(effectiveDomain, MailRouteKind.Intermediary, intermediaryPrincipal!),
            predicates,
            "The effective sender matches an evidenced principal mail route.",
            transportIdentities,
            effectiveSender);
    }

    private static (string? Principal, string? Identity) DirectMatch(string address, string domain) =>
        AcceptedIdentities.SelectMany(entry => entry.Value.Select(identity => (Principal: entry.Key, Identity: identity)))
            .SingleOrDefault(entry => string.Equals(entry.Identity.Contains('@') ? address : domain,
                entry.Identity, StringComparison.OrdinalIgnoreCase));

    private static MailRouteIdentity[] TransportIdentities(
        IReadOnlyList<IntakeTransportEvidence> transportEvidence) =>
        transportEvidence
            .Where(item =>
                item.Source == IntakeEvidenceSource.Sender
                && item.SenderIdentityKind == IntakeSenderIdentityKind.Transport)
            .Select(item => new MailRouteIdentity(
                item.Value.Trim(),
                string.IsNullOrWhiteSpace(item.SourceLabel) ? "outer message" : item.SourceLabel.Trim()))
            .Where(item => item.Address.Length > 0)
            .DistinctBy(item => item.Address, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static MailRouteEvaluationResult Result(
        MailRouteDisposition disposition,
        MailRouteSelection? selectedRoute,
        IReadOnlyList<MailRoutePredicateResult> predicates,
        string reason,
        IReadOnlyList<MailRouteIdentity> transportIdentities,
        MailRouteIdentity? effectiveSender) =>
        new(
            disposition,
            selectedRoute,
            predicates,
            reason,
            Key,
            Version,
            transportIdentities,
            // No original sender is proved; the list is what a stored decision holds.
            [],
            effectiveSender);

    private static void EnsureReadable(IntakeSourceReadResult readResult)
    {
        ArgumentNullException.ThrowIfNull(readResult);
        if (readResult.Status != IntakeSourceReadStatus.Readable || readResult.IsIncomplete)
        {
            throw new ArgumentException(
                "Mail routing accepts only fully readable, complete reader results.",
                nameof(readResult));
        }
    }

    internal static bool TryGetMailboxDomain(string address, out string domain)
    {
        domain = string.Empty;
        var separator = address.IndexOf('@');
        if (separator <= 0
            || separator != address.LastIndexOf('@')
            || separator == address.Length - 1
            || address.Any(char.IsWhiteSpace)
            || address.Contains('<')
            || address.Contains('>'))
        {
            return false;
        }

        domain = address[(separator + 1)..];
        return true;
    }
}
