using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Custody;
using Pegasus.Core.Identity;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Lifecycle;

/// <summary>
/// Every instructed Case can gain Audit work under its own reference.
/// Only a garage Audit needs its final report sent first. The primary data is
/// copied into the Audit work, with the decisions <see cref="AuditPolicy.ResetsFor"/>
/// names left open for the Audit to make again; the Case moves straight to
/// Report preparation with the same Engineers, and the Audit report is
/// referenced <c>a.{Case/PO}</c> (or <c>ap.{base}</c> on a standalone Audit).
/// No reason is asked: the action is its own record.
/// </summary>
/// <remarks>
/// <c>EditLeaseToken</c> is a non-nullable string, the lease-token type every
/// sibling lifecycle request (for example Return to Engineer) carries.
/// </remarks>
public sealed record CreateAuditRequest(
    Guid CaseId,
    long ExpectedVersion,
    ActionActor Actor,
    string OperationKey,
    string EditLeaseToken,
    bool ContinuesSession = false,
    bool RendersReplacement = false,
    bool ConfirmsReplacement = false,
    Guid? ConfirmedReplacement = null) : IAuditWorkRequest;

public sealed record CreateAuditResult(
    CaseIdentity Case,
    Guid AuditWorkId,
    string AuditReference,
    bool IsReplay) : AuditPrimaryReportResult(IsReplay);

/// <summary>
/// What the store committed: the result and the custody work item that
/// creates the Audit's <c>a.</c> folder, published after the commit.
/// </summary>
public sealed record CreateAuditOutcome(CreateAuditResult Result, Guid CustodyWorkId, bool PublishCustody = true);

/// <summary>
/// The Inspection decisions the Audit's copy starts without, so that the
/// Audit's report waits for them to be made again.
/// </summary>
/// <param name="OpenValuation">
/// No valuation is Selected: the guide cards keep their values, the applied
/// valuations are not copied and Retail, Trade and Engineer's Value start empty.
/// </param>
/// <param name="ClearSalvageValue">The Salvage value starts empty; the category is kept.</param>
/// <param name="OpenRepairSpec">Every repair spec is copied and none is Current.</param>
public sealed record AuditStartingResets(bool OpenValuation, bool ClearSalvageValue, bool OpenRepairSpec)
{
    public static readonly AuditStartingResets None = new(false, false, false);
}

public enum AuditRefusal
{
    NoInstructedCase,
    FinalReportRequired,
    CreatedInError,
    Archived,
    AuditAlreadyExists,
    Held,
    Closed,
    NoAssignedEngineer,
    ClaimSourceLimit
}

/// <summary>
/// What a Claim Source's record says about Audit reports on the Cases that name
/// it. An Administrator sets it on the Claim Source; <see cref="Allow"/> is the
/// setting of every Claim Source until one is changed. A recognised insurer has
/// the same choices (<see cref="InsurerAuditReports"/>).
/// </summary>
public enum ClaimSourceAuditReports
{
    Allow,
    NotOnTotalLoss,
    Never
}

/// <summary>The stored codes of <see cref="ClaimSourceAuditReports"/>.</summary>
public static class ClaimSourceAuditReportsPolicy
{
    public const string AllowCode = "allow";
    public const string NotOnTotalLossCode = "total_loss";
    public const string NeverCode = "never";

    /// <summary>Every code, in the order the choice lists them.</summary>
    public static IReadOnlyList<string> Codes { get; } = [AllowCode, NotOnTotalLossCode, NeverCode];

    public static string ToCode(ClaimSourceAuditReports setting) => setting switch
    {
        ClaimSourceAuditReports.Allow => AllowCode,
        ClaimSourceAuditReports.NotOnTotalLoss => NotOnTotalLossCode,
        ClaimSourceAuditReports.Never => NeverCode,
        _ => throw new ArgumentOutOfRangeException(nameof(setting), "The Audit reports setting is invalid.")
    };

    public static ClaimSourceAuditReports Parse(string code) => code switch
    {
        AllowCode => ClaimSourceAuditReports.Allow,
        NotOnTotalLossCode => ClaimSourceAuditReports.NotOnTotalLoss,
        NeverCode => ClaimSourceAuditReports.Never,
        _ => throw new InvalidDataException($"Unknown Audit reports setting '{code}'.")
    };

    public static bool IsKnown(string? code) => code is not null && Codes.Contains(code);
}

/// <summary>
/// The audit limit that applies to an instructed Case: the name of the third
/// party insurer or Claim Source it comes from, that one's Audit reports
/// setting and whether the primary CE outcome is a total loss.
/// </summary>
public sealed record CaseAuditLimit(string Name, ClaimSourceAuditReports Setting, bool TotalLoss)
{
    /// <summary>Whether the rule withholds the Audit from this Case.</summary>
    public bool Withholds => Setting switch
    {
        ClaimSourceAuditReports.Never => true,
        ClaimSourceAuditReports.NotOnTotalLoss => TotalLoss,
        _ => false
    };

    /// <summary>
    /// The sentence the Case page and a refused Create audit give when the rule
    /// withholds the Audit; the rule that applies is named in its brackets.
    /// </summary>
    public string Notice => Setting == ClaimSourceAuditReports.Never
        ? $"Audit not produced — {Name} rule (no audit on any Case)."
        : $"Audit not produced — {Name} rule (no audit on Total loss).";
}

public sealed class AuditCreationException(Guid caseId, AuditRefusal refusal, CaseAuditLimit? limit = null)
    : Exception(AuditPolicy.Message(refusal, limit))
{
    public Guid CaseId { get; } = caseId;

    public AuditRefusal Refusal { get; } = refusal;
}

/// <summary>The one Create audit rule, shared by the use case and the Case page.</summary>
public static class AuditPolicy
{
    private const string TotalLossOutcomeCode = "total_loss";

    /// <summary>Anyone who may act on the Case can undo its unsent Audit outside a hold.</summary>
    public static bool CanUndo(
        CaseLifecycleState state, bool archived, bool hasAudit, bool sentOrSending) =>
        hasAudit && !sentOrSending && !archived
        && state is not (CaseLifecycleState.Held or CaseLifecycleState.ReportSent)
        && !CaseLifecycleRules.IsTerminal(state);

    /// <summary>The primary may have been sent, or its mark withdrawn, since Create audit.</summary>
    public static CaseLifecycleState RestoredState(CaseLifecycleState beforeCreate, bool primarySent) =>
        primarySent ? CaseLifecycleState.ReportSent
        : beforeCreate == CaseLifecycleState.ReportSent ? CaseLifecycleState.ReportPreparation
        : beforeCreate;

    public static string UndoHistoryLine(string auditReference, string actorName) =>
        $"Audit {auditReference} undone by {actorName}";

    public static bool OffersCreate(CaseType type) =>
        type is CaseType.Inspection or CaseType.Audit;

    public static AuditRefusal? Refusal(
        CaseType caseType,
        CaseWorkflowRecord workflow,
        CaseWorkSet? works,
        CaseAuditLimit? limit = null,
        bool finalReportSent = false)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        return Refusal(
            caseType,
            workflow.State,
            workflow.Archive is not null,
            works?.HasAudit == true,
            workflow.AssignedEngineerId is not null,
            limit,
            workflow.AuditWorkflow,
            finalReportSent);
    }

    /// <summary>Actions and the command under lock use the same facts, independently of the profile.</summary>
    public static AuditRefusal? Refusal(
        CaseType caseType,
        CaseLifecycleState state,
        bool archived,
        bool hasAudit,
        bool hasAssignedEngineer,
        CaseAuditLimit? limit = null,
        AuditWorkflowKind auditWorkflow = AuditWorkflowKind.OriginalEngineerReport,
        bool finalReportSent = false)
    {
        if (!OffersCreate(caseType))
        {
            return AuditRefusal.NoInstructedCase;
        }

        if (state == CaseLifecycleState.CreatedInError)
        {
            return AuditRefusal.CreatedInError;
        }

        if (archived)
        {
            return AuditRefusal.Archived;
        }

        if (hasAudit)
        {
            return AuditRefusal.AuditAlreadyExists;
        }

        if (state == CaseLifecycleState.Held)
        {
            return AuditRefusal.Held;
        }

        if (CaseLifecycleRules.IsTerminal(state))
        {
            return AuditRefusal.Closed;
        }

        if (!hasAssignedEngineer)
        {
            return AuditRefusal.NoAssignedEngineer;
        }

        if (caseType == CaseType.Audit && auditWorkflow == AuditWorkflowKind.GarageAuthorisationAndInvoice
            && !finalReportSent)
        {
            return AuditRefusal.FinalReportRequired;
        }

        return limit?.Withholds == true ? AuditRefusal.ClaimSourceLimit : null;
    }

    /// <summary>
    /// The one of a profile's two prompts that a Case follows. A garage
    /// Audit follows neither: its Create audit waits for the final report.
    /// </summary>
    public static CreateAuditPrompt PromptFor(
        CaseType type, AuditWorkflowKind workflow, CreateAuditPrompt inspection, CreateAuditPrompt standaloneAudit) => type switch
    {
        CaseType.Inspection => inspection,
        CaseType.Audit when workflow == AuditWorkflowKind.OriginalEngineerReport => standaloneAudit,
        _ => CreateAuditPrompt.Never
    };

    /// <summary>
    /// Whether Create audit would be suggested at delivery, before applying
    /// the Claim Source's rule. Only then can that rule give a notice beside Send.
    /// </summary>
    public static bool TakesAuditStep(CaseSectionFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (Refusal(frame.Summary.CaseType, frame.Workflow, frame.Works) is not null)
        {
            return false;
        }

        return frame.CreateAuditPrompt switch
        {
            CreateAuditPrompt.Always => true,
            CreateAuditPrompt.OnTotalLoss => frame.PrimaryOriginalReportOutcome == TotalLossOutcomeCode
                || frame.PrimaryAssessmentOutcome == TotalLossOutcomeCode,
            _ => false
        };
    }

    public static string Message(AuditRefusal refusal, CaseAuditLimit? limit = null) => refusal switch
    {
        AuditRefusal.NoInstructedCase => "The case was not found.",
        AuditRefusal.FinalReportRequired => "Send the final report first.",
        AuditRefusal.CreatedInError => "A case recorded as created in error cannot have an audit created from it.",
        AuditRefusal.Archived => "An archived case cannot have an audit created from it.",
        AuditRefusal.AuditAlreadyExists => "This case already has its audit.",
        AuditRefusal.Held => "A held case cannot have an audit created from it.",
        AuditRefusal.Closed => "A closed case cannot have an audit created from it.",
        AuditRefusal.NoAssignedEngineer => CaseLifecycleRules.AssignedEngineerRequired,
        AuditRefusal.ClaimSourceLimit => (limit ?? throw new ArgumentNullException(nameof(limit))).Notice,
        _ => throw new ArgumentOutOfRangeException(nameof(refusal), refusal, null)
    };

    /// <summary>
    /// What the Audit's copy leaves open, from the Inspection's outcome when
    /// Create audit runs. A Total loss opens
    /// the valuation and the Salvage value; Repairable, Cash in lieu and
    /// Contract repair open the repair spec; no outcome copies everything.
    /// </summary>
    public static AuditStartingResets ResetsFor(string? inspectionOutcome) => inspectionOutcome switch
    {
        "total_loss" => new AuditStartingResets(OpenValuation: true, ClearSalvageValue: true, OpenRepairSpec: false),
        "repairable" or "cash_in_lieu" or "contract_repair" =>
            new AuditStartingResets(OpenValuation: false, ClearSalvageValue: false, OpenRepairSpec: true),
        _ => AuditStartingResets.None
    };

    /// <summary>The assessment field paths the Audit's copy starts without.</summary>
    public static IReadOnlySet<string> OpenedFieldPaths(AuditStartingResets resets)
    {
        ArgumentNullException.ThrowIfNull(resets);
        var paths = new HashSet<string>(StringComparer.Ordinal);
        if (resets.OpenValuation)
        {
            paths.Add(AssessmentVocabulary.ValueRetail);
            paths.Add(AssessmentVocabulary.ValueTrade);
            paths.Add(AssessmentVocabulary.ValueEngineer);
        }

        if (resets.ClearSalvageValue)
        {
            paths.Add(AssessmentVocabulary.SalvageValue);
        }

        return paths;
    }

    /// <summary>The history line: "Audit a.QDOS26214 created by {name}".</summary>
    public static string HistoryLine(string auditReference, string actorName) =>
        $"Audit {auditReference} created by {actorName}";
}

/// <summary>
/// Carries out Create audit in one transaction. The store reads the Case under
/// its lock and applies <see cref="AuditPolicy"/> and the assigned Engineer's
/// eligibility to what it read, except for a replay of an operation it already
/// committed, which it answers from its record.
/// </summary>
public interface ICreateAuditStore
{
    Task<CreateAuditOutcome> CreateAsync(CreateAuditRequest request, CancellationToken cancellationToken);
}

public interface ICreateAudit
{
    Task<CreateAuditResult> ExecuteAsync(CreateAuditRequest request, CancellationToken cancellationToken);
}

public sealed class CreateAudit(
    ICreateAuditStore store,
    ICommittedExternalWorkPublisher committedExternalWorkPublisher,
    CaseReportActs reportActs) : ICreateAudit
{
    private readonly ICreateAuditStore _store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly ICommittedExternalWorkPublisher _committedExternalWorkPublisher = committedExternalWorkPublisher
        ?? throw new ArgumentNullException(nameof(committedExternalWorkPublisher));
    private readonly CaseReportActs _reportActs = reportActs ?? throw new ArgumentNullException(nameof(reportActs));

    public async Task<CreateAuditResult> ExecuteAsync(
        CreateAuditRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Actor);
        // The same authorisation every Actions-menu lifecycle action applies.
        StaffAuthorization.Require(request.Actor, StaffAccessRight.PerformCasework);
        if (request.CaseId == Guid.Empty || request.ExpectedVersion < 0)
        {
            throw new ArgumentException("A case identifier and expected version are required.", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.OperationKey) || string.IsNullOrWhiteSpace(request.EditLeaseToken))
        {
            throw new ArgumentException("An operation key and an edit lease are required.", nameof(request));
        }

        var operationKey = request.OperationKey.Trim();
        var editLeaseToken = request.EditLeaseToken.Trim();
        if (operationKey.Length > 100 || editLeaseToken.Length > CaseEditAuthority.LeaseTokenLength)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "The operation key or edit lease is too long.");
        }

        var trimmed = request with { OperationKey = operationKey, EditLeaseToken = editLeaseToken };
        var outcome = await _store.CreateAsync(trimmed, cancellationToken);
        if (!outcome.Result.IsReplay && outcome.PublishCustody)
        {
            await _committedExternalWorkPublisher.PublishAsync(outcome.CustodyWorkId, cancellationToken);
        }

        var workId = outcome.Result.AuditWorkId;
        return await AuditReplacementPress.RunAsync(
            _reportActs,
            trimmed,
            editLeaseToken,
            outcome.Result,
            kind => AuditReplacementKeys.For(workId, kind),
            async () => (await _store.CreateAsync(trimmed, cancellationToken)).Result,
            cancellationToken) is { } press
                ? outcome.Result with
                {
                    Observed = press.Observed,
                    ReplacementDocuments = press.Documents,
                    PressFailure = press.Failure
                }
                : outcome.Result;
    }
}
