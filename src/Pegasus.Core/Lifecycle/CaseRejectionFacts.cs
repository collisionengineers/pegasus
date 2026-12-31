using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Operations;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Lifecycle;

/// <summary>
/// What one Case closed as Collision Engineers rejected supplies to the Case
/// rejection template (<see cref="EmailTemplatePurpose.CaseRejection"/>;
/// see docs/product/cases.md). The template, its placeholders and its
/// built-in body belong to <see cref="EmailTemplates"/>.
/// </summary>
/// <remarks>
/// A fact that was not recorded has no value, so its line is left out of the
/// rendered body. <paramref name="Reason"/> is the reason staff gave in the
/// Close case dialog; <paramref name="Greeting"/> is the report delivery's
/// (<see cref="ReportDispatchPolicy.Greeting(DateTimeOffset)"/>).
/// </remarks>
public sealed record CaseRejectionFacts(
    string? Greeting,
    string? Registration,
    string? Claimant,
    string? CaseReference,
    string? PrincipalName,
    string? Reason)
{
    /// <summary>Whether this is a rejected Case's reply to its own instruction.</summary>
    public static bool IsInstructionReply(CaseHeader? details, StaffMailComposeMode mode,
        Guid? messageId, CaseInstructionEmail? instruction) =>
        details?.Workflow.State == CaseLifecycleState.CollisionEngineersRejected
        && mode == StaffMailComposeMode.Reply
        && messageId is { } id
        && instruction?.RetainedMessageId == id;

    /// <summary>The placeholder values this Case supplies, by placeholder name.</summary>
    public IReadOnlyDictionary<string, string?> Values() =>
        new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [EmailTemplates.Greeting] = Greeting,
            [EmailTemplates.Registration] = Registration,
            [EmailTemplates.Claimant] = Claimant,
            [EmailTemplates.CaseReference] = CaseReference,
            [EmailTemplates.PrincipalName] = PrincipalName,
            [EmailTemplates.Reason] = Reason
        };

    /// <summary>
    /// A new rejection message's subject: the registration and the claimant,
    /// as a new chaser's. A reply keeps
    /// "Re:" the instruction's subject.
    /// </summary>
    public string Subject() => CaseMailSubject.RegistrationAndClaimant(Registration, Claimant);
}

/// <summary>The reason a closed Case's disposition was recorded with.</summary>
public interface ICaseClosureReasonQueries
{
    /// <summary>
    /// The reason given when <paramref name="caseId"/> was last closed as
    /// <paramref name="outcome"/>; null when it never was, or no reason stands.
    /// </summary>
    Task<string?> GetAsync(Guid caseId, CaseClosureOutcome outcome, CancellationToken cancellationToken);
}

/// <summary>What a rejection e-mail opens with: a new message's subject, and the body.</summary>
public sealed record CaseRejectionEmail(string Subject, string Body);

/// <summary>
/// The Case history line a rejected close writes when staff left the
/// rejection e-mail tick unticked, and the background record a dismissal
/// without a send writes (operator, 10 December 2026).
/// </summary>
public static class CaseRejectionEmailPolicy
{
    public const string NotSentEventType = "rejection_email_not_sent";
    public const string NotSentHistory = "Rejection e-mail not sent";

    /// <summary>
    /// Whether <paramref name="request"/> closes a Case as Collision Engineers
    /// rejected with the rejection e-mail tick declined in Close case.
    /// </summary>
    public static bool RecordsNotSent(CloseCaseRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Outcome == CaseClosureOutcome.CollisionEngineersRejected
            && request.RejectionEmailDeclined;
    }
}

/// <summary>
/// Records the rejection e-mail as not sent when the dialogue a rejected close
/// opened is dismissed without a send (operator, 10 December 2026).
/// </summary>
public interface ICaseRejectionEmailStore
{
    Task RecordNotSentAsync(Guid caseId, ActionActor actor, CancellationToken cancellationToken);
}

/// <summary>
/// The act behind the rejection e-mail dialogue's dismissal: the store checks
/// the Case is still closed as rejected, no line was already written for that
/// close, and no send was made since it.
/// </summary>
public sealed class RecordRejectionEmailNotSent(ICaseRejectionEmailStore store)
{
    private readonly ICaseRejectionEmailStore _store = store ?? throw new ArgumentNullException(nameof(store));

    public Task ExecuteAsync(Guid caseId, ActionActor actor, CancellationToken cancellationToken)
    {
        if (caseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(caseId));
        }
        ArgumentNullException.ThrowIfNull(actor);
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        return _store.RecordNotSentAsync(caseId, actor, cancellationToken);
    }
}

/// <summary>
/// The Case rejection template rendered for one Case, which the e-mail
/// dialogue opens on after Close case. Only a Case
/// that stands closed as Collision Engineers rejected has one; for
/// any other Case there is none, so nothing is pre-filled.
/// </summary>
public sealed class RenderCaseRejectionEmail(
    RenderEmailTemplate renderTemplate,
    ICaseClosureReasonQueries closureReasons,
    TimeProvider clock)
{
    public async Task<CaseRejectionEmail?> ExecuteAsync(
        ActionActor actor,
        CaseHeader details,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(details);
        if (details.Workflow.State != CaseLifecycleState.CollisionEngineersRejected)
        {
            return null;
        }

        var facts = new CaseRejectionFacts(
            ReportDispatchPolicy.Greeting(clock.GetUtcNow()),
            details.Summary.Registration,
            details.Summary.Claimant,
            details.Summary.Reference,
            details.Summary.Principal,
            await closureReasons.GetAsync(
                details.Summary.CaseId, CaseClosureOutcome.CollisionEngineersRejected, cancellationToken)
                .ConfigureAwait(false));
        return new(
            facts.Subject(),
            await renderTemplate.ExecuteAsync(
                actor, EmailTemplatePurpose.CaseRejection, facts.Values(), cancellationToken)
                .ConfigureAwait(false));
    }
}
