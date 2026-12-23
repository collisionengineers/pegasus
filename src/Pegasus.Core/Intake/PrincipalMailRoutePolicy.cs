using System.Collections.Immutable;

namespace Pegasus.Core.Intake;

/// <summary>
/// The evidenced principal mail routes: prove the Principal route from the effective
/// sender (unwrapping a staff forward to the proved original sender). Route identity is a
/// different fact from message-type classification and case association, which stay with
/// their own policies.
/// </summary>
public sealed class PrincipalMailRoutePolicy : IMailRoutePolicy
{
    public const string Key = "principal_mail_route";
    public const int Version = 1;
    private const string StaffTransportDomain = "collisionengineers.co.uk";

    /// <summary>
    /// The approved mailbox staff forward Principal mail into from desk@,
    /// info@ and engineers@; a staff forward it holds is answered as
    /// though the original had arrived directly.
    /// </summary>
    public const string StaffForwardMailboxAddress = "instructions@" + StaffTransportDomain;

    /// <summary>
    /// The hosted test instance's own mailbox, never approved on
    /// production. Staff forward into it as they do into instructions@, and
    /// the Delete case correspondence tidy treats a forward it holds the same
    /// way. It is answered as itself:
    /// the ruling names instructions@ alone.
    /// </summary>
    public const string TestInstanceMailboxAddress = "pegasustest@" + StaffTransportDomain;

    /// <summary>
    /// Whether the mailbox at <paramref name="address"/> is one staff forward
    /// received mail into, so that the original of a forward it holds goes
    /// with the forward when a Case's correspondence is tidied.
    /// </summary>
    public static bool HoldsStaffForwards(string? address) =>
        string.Equals(address?.Trim(), StaffForwardMailboxAddress, StringComparison.OrdinalIgnoreCase)
        || string.Equals(address?.Trim(), TestInstanceMailboxAddress, StringComparison.OrdinalIgnoreCase);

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
            ["AX"] = ["ax-uk.com", "accidentexchange.com"],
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
    /// Current document boundaries, including the proved original in a staff
    /// forward. An arbitrary attached old email is not a current instruction.
    /// Reuses the route's sender cardinality and the existing forward parser.
    /// </summary>
    internal static IEnumerable<IntakeContentFragment> CurrentInstructionContent(IntakeSourceReadResult readResult)
    {
        var transport = SenderIdentities(readResult.TransportEvidence, IntakeSenderIdentityKind.Transport);
        var originals = OriginalIdentities(readResult.TransportEvidence);
        var selectedOriginal = SelectOriginal(originals, HasInlineOriginal(readResult.TransportEvidence));
        var staffForward = transport.Length == 1 && selectedOriginal is not null
            && TryGetMailboxDomain(transport[0].Address, out var domain)
            && string.Equals(domain, StaffTransportDomain, StringComparison.OrdinalIgnoreCase);
        foreach (var fragment in readResult.Content)
        {
            var nested = fragment.SourceLabel.IndexOf(", attached email ", StringComparison.Ordinal);
            if (nested >= 0 && (!staffForward
                || !fragment.SourceLabel.StartsWith(selectedOriginal!.SourceLabel + ",", StringComparison.Ordinal)
                || fragment.SourceLabel.IndexOf(", attached email ", nested + 1, StringComparison.Ordinal) >= 0))
            {
                continue;
            }
            var headers = staffForward && fragment.Source == IntakeEvidenceSource.EmailBody
                ? StaffForwardBodyCleaner.ForwardedHeaderPattern.Matches(fragment.Text)
                    .Cast<System.Text.RegularExpressions.Match>()
                : Enumerable.Empty<System.Text.RegularExpressions.Match>();
            // The old one-sender path considered only the first header.
            if (originals.Length == 1) headers = headers.Take(1);
            var senderHeader = headers.FirstOrDefault(match => StaffForwardBodyCleaner.HeaderAddresses(match.Groups["from"].Value)
                .Any(address => string.Equals(address, selectedOriginal!.Address, StringComparison.OrdinalIgnoreCase)));
            var forwardedBody = senderHeader is not null;
            if (fragment.Locator?.MessagePart == IntakeMessagePart.QuotedHistory && !forwardedBody)
            {
                continue;
            }
            if (forwardedBody)
            {
                yield return fragment with
                {
                    Text = StaffForwardBodyCleaner.FreshBody(
                        StaffForwardBodyCleaner.Clean(fragment.Text[senderHeader!.Index..], isStaffForward: true),
                        isStaffForward: true)
                };
            }
            else
            {
                yield return fragment;
            }
        }
    }

    /// <summary>Whether the transport sender is on the Collision Engineers domain.</summary>
    public static bool IsStaffTransportSender(string? transportSenderAddress) =>
        !string.IsNullOrWhiteSpace(transportSenderAddress)
        && TryGetMailboxDomain(transportSenderAddress, out var domain)
        && string.Equals(domain, StaffTransportDomain, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The effective sender for a retained message whose route decision
    /// intake processing has not written yet: the same staff-forward unwrap
    /// <see cref="Evaluate"/> performs, applied to the two facts retention
    /// already holds — the transport sender and the forwarded header inside
    /// the retained body. The rule lives here, beside the one it mirrors,
    /// so the two cannot drift; the route decision stays authoritative and
    /// supersedes this the moment it exists.
    ///
    /// Fails closed. Anything that is not unambiguously a staff forward
    /// carrying a single external original sender yields null, so the
    /// surface shows a pending state rather than a wrong name.
    /// </summary>
    public static string? ProvisionalEffectiveSender(
        string? transportSenderAddress,
        string? retainedBodyPlainText,
        string? arrivedInMailbox,
        IReadOnlyList<string>? toAddresses)
    {
        if (IsStaffCopy(transportSenderAddress, arrivedInMailbox, toAddresses)
            || string.IsNullOrWhiteSpace(transportSenderAddress)
            || string.IsNullOrWhiteSpace(retainedBodyPlainText)
            || !TryGetMailboxDomain(transportSenderAddress, out var transportDomain)
            || !string.Equals(
                transportDomain,
                StaffTransportDomain,
                StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (StaffForwardBodyCleaner.ForwardedSenderAddress(retainedBodyPlainText)
                is not { } originalSender
            || !TryGetMailboxDomain(originalSender, out var originalDomain)
            || string.Equals(
                originalDomain,
                StaffTransportDomain,
                StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return originalSender;
    }

    /// <summary>
    /// Whether a staff message is our own copy rather than a forward: a staff
    /// message is a forward only when the mailbox it arrived in is in its own
    /// To (operator, 21 December 2026). In Cc or Bcc only, with To holding
    /// someone else, it is a reply or message of ours that the mailbox was
    /// copied into. A source with no arriving mailbox is never judged a copy.
    /// </summary>
    public static bool IsStaffCopy(
        string? transportSenderAddress,
        string? arrivedInMailbox,
        IReadOnlyList<string>? toAddresses) =>
        !string.IsNullOrWhiteSpace(arrivedInMailbox)
        && IsStaffTransportSender(transportSenderAddress)
        && !(toAddresses ?? []).Any(address =>
            string.Equals(address?.Trim(), arrivedInMailbox.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// A read as the arrival proves it: our own copied message carries no
    /// original sender, so the quoted or attached message's "From" is not
    /// taken for one, and it is marked <see cref="IntakeSourceReadResult.IsStaffCopy"/>.
    /// Every other read is unchanged.
    /// </summary>
    public static IntakeSourceReadResult AsReceived(IntakeSourceReadResult readResult, string? arrivedInMailbox)
    {
        ArgumentNullException.ThrowIfNull(readResult);
        var transport = SenderIdentities(readResult.TransportEvidence, IntakeSenderIdentityKind.Transport);
        if (transport.Length != 1
            || readResult.RootEmail is not { } email
            || !IsStaffCopy(transport[0].Address, arrivedInMailbox, email.ToAddresses))
        {
            return readResult;
        }

        return readResult with
        {
            TransportEvidence =
            [
                .. readResult.TransportEvidence.Where(item => item.SenderIdentityKind
                    is not (IntakeSenderIdentityKind.InlineForwardedOriginal or IntakeSenderIdentityKind.AttachedOriginal))
            ],
            IsStaffCopy = true
        };
    }

    /// <summary>
    /// The sender a reply to a Collision Engineers staff forward answers: the
    /// proven original sender, when the transport sender is on the staff domain
    /// and the forward was unwrapped to an external original. Otherwise null,
    /// and the reply answers the message's own Reply-To or From, so a forward
    /// inside the Principal's own organisation is answered to its direct sender.
    /// </summary>
    public static string? StaffForwardOriginalSender(
        string? transportSenderAddress,
        string? effectiveSenderAddress)
    {
        if (string.IsNullOrWhiteSpace(transportSenderAddress)
            || string.IsNullOrWhiteSpace(effectiveSenderAddress)
            || !TryGetMailboxDomain(transportSenderAddress.Trim(), out var transportDomain)
            || !string.Equals(transportDomain, StaffTransportDomain, StringComparison.OrdinalIgnoreCase)
            || !TryGetMailboxDomain(effectiveSenderAddress.Trim(), out var originalDomain)
            || string.Equals(originalDomain, StaffTransportDomain, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return effectiveSenderAddress.Trim();
    }

    public MailRouteEvaluationResult Evaluate(
        IntakeSourceReadResult readResult,
        InstructionPolicySelection? instruction = null,
        IntermediaryDomains? intermediaries = null)
    {
        EnsureReadable(readResult);
        intermediaries ??= IntermediaryDomains.Empty;

        var transportIdentities = SenderIdentities(
            readResult.TransportEvidence,
            IntakeSenderIdentityKind.Transport);
        var originalIdentities = OriginalIdentities(readResult.TransportEvidence);
        var hasOneTransportSender = transportIdentities.Length == 1;
        var transportDomain = string.Empty;
        var hasValidTransportSender = hasOneTransportSender
            && TryGetMailboxDomain(transportIdentities[0].Address, out transportDomain);
        var isStaffForward = hasValidTransportSender
            && !readResult.IsStaffCopy
            && string.Equals(
                transportDomain,
                StaffTransportDomain,
                StringComparison.OrdinalIgnoreCase);
        var hasOneOriginalSender = originalIdentities.Length == 1;
        var multiInline = HasMultipleInlineOriginals(readResult.TransportEvidence);
        var malformedInline = multiInline && readResult.TransportEvidence.Any(item =>
            item.Source == IntakeEvidenceSource.Sender
            && item.SenderIdentityKind == IntakeSenderIdentityKind.InlineForwardedOriginal
            && !TryGetMailboxDomain(item.Value.Trim(), out _));
        var selectedOriginal = malformedInline ? null
            : SelectOriginal(originalIdentities, HasInlineOriginal(readResult.TransportEvidence), intermediaries);
        var originalDomain = string.Empty;
        var hasValidOriginalSender = selectedOriginal is not null
            && TryGetMailboxDomain(selectedOriginal.Address, out originalDomain);
        var hasExternalOriginalSender = hasValidOriginalSender
            && !string.Equals(
                originalDomain,
                StaffTransportDomain,
                StringComparison.OrdinalIgnoreCase);
        var effectiveSender = isStaffForward
            ? hasExternalOriginalSender
                ? selectedOriginal
                : null
            : hasValidTransportSender
                ? transportIdentities[0]
                : null;
        var effectiveDomain = string.Empty;
        var hasValidEffectiveSender = effectiveSender is not null
            && TryGetMailboxDomain(effectiveSender.Address, out effectiveDomain);
        var directMatch = hasValidEffectiveSender ? DirectMatch(effectiveSender!.Address, effectiveDomain) : default;
        var matchedPrincipal = directMatch.Principal;
        var matchesDirectIdentity = matchedPrincipal is not null;
        var intermediaryPrincipal = instruction is { Outcome: InstructionPolicySelectionOutcome.Selected }
            ? instruction.Policy?.PrincipalCode
            : null;
        var matchesIntermediary = hasValidEffectiveSender
            && intermediaryPrincipal is not null
            && intermediaries.IsIntermediaryFor(effectiveSender!.Address, intermediaryPrincipal);

        MailRoutePredicateResult[] predicates =
        [
            new(
                "direct.sender-exactly-one",
                hasOneTransportSender,
                hasOneTransportSender
                    ? "Exactly one consistent transport sender address was supplied."
                    : $"Expected one consistent transport sender address; found {transportIdentities.Length}."),
            new(
                "forward.staff-transport",
                isStaffForward,
                isStaffForward
                    ? "The transport sender uses the Collision Engineers staff domain."
                    : "The transport sender is not a Collision Engineers staff forward."),
            new(
                multiInline ? "forward.original-single-direct-match" : "forward.original-exactly-one",
                multiInline ? selectedOriginal is not null : hasOneOriginalSender,
                multiInline
                    ? selectedOriginal is not null
                        ? "Exactly one original sender matches a direct Principal route."
                        : "The original senders do not prove a single direct Principal route."
                    : hasOneOriginalSender
                        ? "Exactly one original sender address was supplied."
                        : $"Expected one original sender address for a staff forward; found {originalIdentities.Length}."),
            new(
                "forward.original-external",
                hasExternalOriginalSender,
                hasExternalOriginalSender
                    ? "The original sender is external to Collision Engineers."
                    : "No unambiguous external original sender was proved."),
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
                originalIdentities,
                null);
        }

        if (!hasValidTransportSender)
        {
            return Result(
                MailRouteDisposition.NeedsSorting,
                null,
                predicates,
                "The transport sender address is malformed.",
                transportIdentities,
                originalIdentities,
                null);
        }

        if (isStaffForward && selectedOriginal is null)
        {
            return Result(
                MailRouteDisposition.NeedsSorting,
                null,
                predicates,
                "A staff-forwarded message requires exactly one consistent original sender.",
                transportIdentities,
                originalIdentities,
                null);
        }

        if (isStaffForward && !hasValidOriginalSender)
        {
            return Result(
                MailRouteDisposition.NeedsSorting,
                null,
                predicates,
                "The original sender address is malformed.",
                transportIdentities,
                originalIdentities,
                null);
        }

        if (isStaffForward && !hasExternalOriginalSender)
        {
            return Result(
                MailRouteDisposition.NeedsSorting,
                null,
                predicates,
                "The original sender does not prove an external mail route.",
                transportIdentities,
                originalIdentities,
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
                originalIdentities,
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
                originalIdentities,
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
            originalIdentities,
            effectiveSender);
    }

    internal static bool HasMultipleInlineOriginals(IReadOnlyList<IntakeTransportEvidence> evidence) =>
        SenderIdentities(evidence, IntakeSenderIdentityKind.AttachedOriginal).Length == 0
        && evidence.Where(item => item.Source == IntakeEvidenceSource.Sender
                && item.SenderIdentityKind == IntakeSenderIdentityKind.InlineForwardedOriginal)
            .Select(item => item.Value.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any();

    private static bool HasInlineOriginal(IReadOnlyList<IntakeTransportEvidence> evidence)
    {
        var inline = SenderIdentities(evidence, IntakeSenderIdentityKind.InlineForwardedOriginal);
        var attached = SenderIdentities(evidence, IntakeSenderIdentityKind.AttachedOriginal);
        return inline.Length > 0 && (inline.Length == 1 || attached.Length == 0);
    }

    private static (string? Principal, string? Identity) DirectMatch(string address, string domain) =>
        AcceptedIdentities.SelectMany(entry => entry.Value.Select(identity => (Principal: entry.Key, Identity: identity)))
            .SingleOrDefault(entry => string.Equals(entry.Identity.Contains('@') ? address : domain,
                entry.Identity, StringComparison.OrdinalIgnoreCase));

    private static MailRouteIdentity? SelectOriginal(
        MailRouteIdentity[] originals, bool inline, IntermediaryDomains? intermediaries = null)
    {
        if (originals.Length == 1) return originals[0];
        if (!inline || originals.Any(original => !TryGetMailboxDomain(original.Address, out _))) return null;
        var matching = originals.Where(original =>
        {
            _ = TryGetMailboxDomain(original.Address, out var domain);
            return !string.Equals(domain, StaffTransportDomain, StringComparison.OrdinalIgnoreCase)
                && DirectMatch(original.Address, domain).Principal is not null;
        }).Take(2).ToArray();
        if (matching.Length != 1) return null;
        if (intermediaries is not null && originals.Any(original =>
                !string.Equals(original.Address, matching[0].Address, StringComparison.OrdinalIgnoreCase)
                && intermediaries.PrincipalCodesFor(original.Address).Count > 0)) return null;
        return matching[0];
    }

    /// <summary>
    /// The original sender of a staff forward. A forwarded-message header in
    /// the forward's body names it; an e-mail the forwarded message carried
    /// as an attachment is then just an attachment, not a second original.
    /// Without such a header, the e-mail
    /// staff attached is the original.
    /// </summary>
    private static MailRouteIdentity[] OriginalIdentities(
        IReadOnlyList<IntakeTransportEvidence> transportEvidence)
    {
        var inline = SenderIdentities(transportEvidence, IntakeSenderIdentityKind.InlineForwardedOriginal);
        var attached = SenderIdentities(transportEvidence, IntakeSenderIdentityKind.AttachedOriginal);
        // The earlier reader emitted no inline identity for multiple senders,
        // so an attached original then owned the route.
        return inline.Length > 1 && attached.Length > 0 ? attached
            : inline.Length > 0 ? inline : attached;
    }

    private static MailRouteIdentity[] SenderIdentities(
        IReadOnlyList<IntakeTransportEvidence> transportEvidence,
        params IntakeSenderIdentityKind[] kinds) =>
        transportEvidence
            .Where(item =>
                item.Source == IntakeEvidenceSource.Sender
                && kinds.Contains(item.SenderIdentityKind))
            .Select(item => new MailRouteIdentity(
                item.Value.Trim(),
                string.IsNullOrWhiteSpace(item.SourceLabel)
                    ? kinds.Length == 1 && kinds[0] == IntakeSenderIdentityKind.Transport
                        ? "outer message"
                        : "original message"
                    : item.SourceLabel.Trim()))
            .Where(item => item.Address.Length > 0)
            .DistinctBy(item => item.Address, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static MailRouteEvaluationResult Result(
        MailRouteDisposition disposition,
        MailRouteSelection? selectedRoute,
        IReadOnlyList<MailRoutePredicateResult> predicates,
        string reason,
        IReadOnlyList<MailRouteIdentity> transportIdentities,
        IReadOnlyList<MailRouteIdentity> originalIdentities,
        MailRouteIdentity? effectiveSender) =>
        new(
            disposition,
            selectedRoute,
            predicates,
            reason,
            Key,
            Version,
            transportIdentities,
            originalIdentities,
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
