using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Notifications;

namespace Pegasus.Core.Intake;

/// <summary>
/// One Case that carries the message's vehicle registration, with the Case's
/// own incident date where the case-match index has one. The date narrows a
/// registration that several Cases share (D15); it never selects a Case on its
/// own.
/// </summary>
public sealed record MailAssociationRegistrationCandidate(Guid CaseId, DateOnly? IncidentDate);

/// <summary>
/// The evidence one retained inbound message offers the automatic association
/// policy.
/// </summary>
/// <remarks>
/// Every candidate set holds only Cases that can take an association: the store
/// drops an archived Case before the intersection (D16). A Triage Case is one
/// of them: a reply links to the Triage as a reply links to a Case. The thread
/// and reply-header sets name the Triage a message opened as well as the Case a
/// message stands linked to; the claim reference and registration sets never
/// name a Triage, which has no match index entry or Case data.
/// </remarks>
public sealed record AutomaticMailCaseAssociationEvidence(
    Guid IntakeReceiptId,
    long IntakeVersion,
    string MailboxId,
    string? ConversationIdentity,
    string? NormalizedVehicleRegistration,
    DateOnly? IncidentDate,
    IReadOnlyList<Guid> ThreadCaseIds,
    IReadOnlyList<Guid> ReplyCaseIds,
    IReadOnlyList<Guid> ClaimReferenceCaseIds,
    IReadOnlyList<MailAssociationRegistrationCandidate> RegistrationCandidates)
{
    public string Fingerprint => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        JsonSerializer.Serialize(new
        {
            IntakeReceiptId,
            IntakeVersion,
            MailboxId,
            ConversationIdentity,
            NormalizedVehicleRegistration,
            IncidentDate,
            ThreadCaseIds = ThreadCaseIds.Distinct().Order().ToArray(),
            ReplyCaseIds = ReplyCaseIds.Distinct().Order().ToArray(),
            ClaimReferenceCaseIds = ClaimReferenceCaseIds.Distinct().Order().ToArray(),
            RegistrationCandidates = RegistrationCandidates
                .Distinct()
                .OrderBy(candidate => candidate.CaseId)
                .ThenBy(candidate => candidate.IncidentDate)
                .ToArray()
        }))));
}

/// <summary>
/// What the other copies of one e-mail already hold: the same message
/// delivered to another approved mailbox and, for a staff forward with a
/// proven original sender, the message it forwarded
/// (<see cref="RetainedMailReplyTarget"/>). A second copy takes the first
/// copy's Case or Triage and opens nothing of its own. Empty for a receipt
/// that is not mailbox mail or has itself opened a Triage.
/// </summary>
/// <param name="HeldCaseIds">The Cases the copies hold, a Triage Case included.</param>
/// <param name="LinkableCaseIds">Those of them that can take an association.</param>
/// <param name="TriageOpened">A copy opened a Triage. One only linked to an older Triage has not.</param>
public sealed record SameMailCopies(
    IReadOnlyList<Guid> HeldCaseIds,
    IReadOnlyList<Guid> LinkableCaseIds,
    bool TriageOpened)
{
    public static SameMailCopies None { get; } = new([], [], false);
}

public interface IAutomaticMailCaseAssociationEvidenceQueries
{
    Task<SameMailCopies> GetCopiesAsync(Guid intakeReceiptId, CancellationToken cancellationToken);

    /// <param name="photographRegistration">
    /// The registration the message's photographs read, inside its PDF or
    /// attached beside it: the message's registration when it names none of
    /// its own.
    /// </param>
    Task<AutomaticMailCaseAssociationEvidence?> GetAsync(
        Guid intakeReceiptId,
        string? photographRegistration,
        CancellationToken cancellationToken);
}

/// <summary>
/// Associates one retained inbound message with the one Case every linking
/// signal agrees on: the exact mailbox conversation, the In-Reply-To and
/// References headers, a claim reference the subject or body names, and the
/// vehicle registration narrowed by incident date (D5, D13–D16; items F,
/// T–W, operator, 27 October 2026). Every signal that has any candidate
/// contributes its whole candidate set and the sets are intersected, so a
/// broader signal no longer vetoes a narrower one that agrees with it. The
/// receipt's recorded case-match decision still outranks them: a Case it
/// eliminated is never the target, and an Ambiguous decision links nothing.
/// (the shared eliminator). An e-mail that is itself a new instruction with
/// its own claim reference and registration creates its own Case, even when it
/// replies to an e-mail on another Case (operator, 11 December 2026): thread
/// and reply headers alone never link it (<see cref="IsOwnNewInstruction"/>).
/// The
/// target may be a Triage Case: a reply links to the Triage as a reply links
/// to a Case. The plate the message's photographs read, inside its PDF or
/// attached beside it, is its registration when it names none. Ahead of all
/// of that, a second copy of an e-mail takes the one Case the other copy
/// holds (<see cref="SameMailCopies"/>).
/// </summary>
public sealed class AssociateRetainedMailWithCase(
    IAutomaticMailCaseAssociationEvidenceQueries evidenceQueries,
    IAutomaticCaseAssociationStore associationStore,
    TimeProvider timeProvider,
    ICaseStaffNotifier? caseNotifier = null)
{
    public const string PolicyKey = "mail_case_association";
    public const int PolicyVersion = 4;
    public const string SameMessagePolicyKey = "same_message";
    public const int SameMessagePolicyVersion = 1;
    private const string SystemActor = "system-worker:intake-processing";

    /// <summary>The linking signals, in the order the reason names them.</summary>
    internal enum MailAssociationSignal
    {
        ConversationThread,
        ReplyHeaders,
        ClaimReference,
        VehicleRegistration
    }

    internal sealed record MailAssociationTarget(
        Guid CaseId,
        IReadOnlyList<MailAssociationSignal> Signals);

    /// <summary>What the receipt's other copies already hold.</summary>
    public Task<SameMailCopies> CopiesAsync(IntakeReceipt receipt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        return receipt.SourceIdentity.Channel == IntakeSourceChannel.Mailbox
            ? evidenceQueries.GetCopiesAsync(receipt.Id, cancellationToken)
            : Task.FromResult(SameMailCopies.None);
    }

    /// <summary>
    /// Associates a mailbox receipt that holds no Case, reading its
    /// photographs first: the plate they read, inside its PDF or attached
    /// beside it, is a mail-linking signal. The receipt's own
    /// processing pass and the thread sibling sweep both come here
    /// (<see cref="AssociateThreadSiblings"/>).
    /// </summary>
    /// <returns>
    /// Null when the receipt is not retained mail, already holds a Case, or
    /// has any association row: a staff unlink is never re-linked.
    /// </returns>
    public async Task<AutomaticCaseAssociationOutcome?> ExecuteForReceiptAsync(
        IntakeReceipt receipt,
        IImageIntakeAutomation? photographs,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        // Any association row, active or reversed by staff, stops the
        // automatic write. Refused here, before a request under this policy
        // version meets the row an earlier version wrote under the same
        // operation key.
        if (receipt.CurrentCaseId is not null
            || receipt.ManualAssociationVersion is not null
            || receipt.SourceIdentity.Channel != IntakeSourceChannel.Mailbox)
        {
            return null;
        }

        // The other copy's Case outranks the four signals, the new-instruction
        // rule and an Ambiguous match. No arrival is notified: the Case's
        // engineer has already been told about this e-mail.
        var copies = await CopiesAsync(receipt, cancellationToken);
        if (copies.HeldCaseIds.Count > 0)
        {
            // Nothing else may place a copy. Several Cases, or an archived
            // one, wait for staff.
            if (copies.HeldCaseIds is not [var copyCaseId] || !copies.LinkableCaseIds.Contains(copyCaseId))
            {
                return null;
            }

            return await associationStore.AssociateFromMatchAsync(
                new(
                    receipt.Id,
                    copyCaseId,
                    SameMessagePolicyKey,
                    SameMessagePolicyVersion,
                    SystemActor,
                    $"same-message-association:{receipt.Id:N}",
                    "Automatic association from the same e-mail."),
                timeProvider.GetUtcNow(),
                cancellationToken);
        }

        var photographRegistration = photographs is null
            ? null
            : await photographs.ReadMailedPhotographsAsync(receipt, cancellationToken);
        return await ExecuteAsync(
            receipt.Id,
            receipt.Decision,
            receipt.CaseMatchDecision,
            photographRegistration,
            cancellationToken);
    }

    public async Task<AutomaticCaseAssociationOutcome?> ExecuteAsync(
        Guid intakeReceiptId,
        IntakeDecision intakeDecision,
        CaseMatchEvaluationResult? caseMatchDecision = null,
        string? photographRegistration = null,
        CancellationToken cancellationToken = default)
    {
        if (intakeReceiptId == Guid.Empty)
        {
            throw new ArgumentException("An intake receipt identifier is required.", nameof(intakeReceiptId));
        }

        // Decided before the evidence read, so an Ambiguous message pays no
        // registration, thread, reply or claim query.
        if (caseMatchDecision?.Outcome == CaseMatchOutcome.Ambiguous)
        {
            return null;
        }

        var evidence = await evidenceQueries.GetAsync(intakeReceiptId, photographRegistration, cancellationToken);
        if (evidence is null
            || SelectTarget(evidence, intakeDecision, caseMatchDecision) is not { } target)
        {
            return null;
        }

        var outcome = await associationStore.AssociateFromMatchAsync(
            new(
                intakeReceiptId,
                target.CaseId,
                PolicyKey,
                PolicyVersion,
                SystemActor,
                $"mail-case-association:{intakeReceiptId:N}",
                $"Automatic association from {DescribeSignals(target.Signals)}.",
                evidence.Fingerprint,
                photographRegistration),
            timeProvider.GetUtcNow(),
            cancellationToken);
        if (outcome == AutomaticCaseAssociationOutcome.Associated && caseNotifier is not null)
        {
            // Work Centre D10 cause 3: the Case's engineer learns an e-mail arrived.
            await caseNotifier.NotifyMailArrivalAsync(target.CaseId, intakeReceiptId, null, cancellationToken);
        }

        return outcome;
    }

    internal static MailAssociationTarget? SelectTarget(
        AutomaticMailCaseAssociationEvidence evidence,
        IntakeDecision intakeDecision,
        CaseMatchEvaluationResult? caseMatchDecision)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        if (IsOwnNewInstruction(evidence, intakeDecision, caseMatchDecision))
        {
            return null;
        }

        var signals = new List<(MailAssociationSignal Signal, IReadOnlySet<Guid> CaseIds)>();
        if (evidence.ThreadCaseIds.Count > 0)
        {
            // The thread is read by mailbox and conversation identity; candidates
            // without one cannot have come from a thread.
            if (string.IsNullOrWhiteSpace(evidence.ConversationIdentity))
            {
                return null;
            }

            signals.Add((MailAssociationSignal.ConversationThread, evidence.ThreadCaseIds.ToHashSet()));
        }

        if (evidence.ReplyCaseIds.Count > 0)
        {
            signals.Add((MailAssociationSignal.ReplyHeaders, evidence.ReplyCaseIds.ToHashSet()));
        }

        if (evidence.ClaimReferenceCaseIds.Count > 0)
        {
            signals.Add((MailAssociationSignal.ClaimReference, evidence.ClaimReferenceCaseIds.ToHashSet()));
        }

        var registration = RegistrationCandidates(evidence);
        if (registration.Count > 0)
        {
            signals.Add((MailAssociationSignal.VehicleRegistration, registration));
        }

        if (signals.Count == 0)
        {
            return null;
        }

        // Every non-empty signal set must contain the target (D16), so a set
        // that still holds several Cases after the intersection links nothing.
        var agreed = signals[0].CaseIds.ToHashSet();
        foreach (var signal in signals.Skip(1))
        {
            agreed.IntersectWith(signal.CaseIds);
        }

        if (agreed.Count != 1)
        {
            return null;
        }

        var target = agreed.Single();
        // Refused after the intersection, never before it: removing an
        // eliminated Case first would promote another Case the signals agree on.
        // A Created in error candidate the decision redirected is listed only as
        // its replacement's RedirectedFromCaseId.
        if (caseMatchDecision is not null
            && caseMatchDecision.Candidates.Any(candidate =>
                candidate.Eliminations.Count > 0
                && (candidate.CaseId == target || candidate.RedirectedFromCaseId == target)))
        {
            return null;
        }

        return new(target, signals.Select(signal => signal.Signal).ToArray());
    }

    /// <summary>
    /// A definitive instruction with its own claim reference and registration,
    /// which the case match found on no Case and no claim reference or
    /// registration signal places on one: it creates its own Case, so thread
    /// and reply headers alone never link it to the Case it replies to
    /// (operator, 11 December 2026). The registration set is the date-narrowed
    /// one, so a narrowing that leaves none counts as none.
    /// </summary>
    private static bool IsOwnNewInstruction(
        AutomaticMailCaseAssociationEvidence evidence,
        IntakeDecision intakeDecision,
        CaseMatchEvaluationResult? caseMatchDecision) =>
        intakeDecision == IntakeDecision.CaseCreated
        && caseMatchDecision is { Outcome: CaseMatchOutcome.NoMatch } decision
        && !string.IsNullOrWhiteSpace(decision.Keys.DurableClaimToken)
        && !string.IsNullOrWhiteSpace(decision.Keys.NormalizedVrm)
        && evidence.ClaimReferenceCaseIds.Count == 0
        && RegistrationCandidates(evidence).Count == 0;

    /// <summary>
    /// The Cases carrying the message's registration. A registration several
    /// Cases share is narrowed by the message's incident date: candidates with
    /// a different date are dropped, and an equal date wins when one is left
    /// (D15). With no date to compare, or with dates still tied, the set stays
    /// as it is and the intersection decides.
    /// </summary>
    private static HashSet<Guid> RegistrationCandidates(
        AutomaticMailCaseAssociationEvidence evidence)
    {
        if (evidence.NormalizedVehicleRegistration is null)
        {
            return [];
        }

        return RegistrationCaseNarrower
            .Narrow(evidence.RegistrationCandidates, evidence.IncidentDate)
            .ToHashSet();
    }

    private static string DescribeSignals(IReadOnlyList<MailAssociationSignal> signals)
    {
        var names = signals.Select(signal => signal switch
        {
            MailAssociationSignal.ConversationThread => "conversation thread",
            MailAssociationSignal.ReplyHeaders => "reply headers",
            MailAssociationSignal.ClaimReference => "claim reference",
            _ => "vehicle registration"
        }).ToArray();
        return names.Length switch
        {
            1 => names[0],
            2 => $"{names[0]} and {names[1]}",
            _ => $"{string.Join(", ", names[..^1])} and {names[^1]}"
        };
    }
}
