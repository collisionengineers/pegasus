using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.PrincipalApi;

namespace Pegasus.Core.Intake;

public enum IntakeAllocationAttemptKind
{
    Automatic,
    StaffCreate,
    StaffRetry
}

public enum IntakeAllocationAttemptStatus
{
    Pending,
    Succeeded,
    Failed
}

public enum IntakeAllocationFailureKind
{
    PrincipalUnavailable,
    ConcurrencyConflict,
    CaseTypeUnavailable,
    Unexpected
}

public enum IntakeAllocationRecoveryDisposition
{
    RetryAfterCorrection,
    ReloadThenRetry,
    ManualReview
}

public enum IntakeAllocationProjectionStatus
{
    Pending,
    Succeeded,
    FailedRecoverable,
    FailedBlocked
}

/// <summary>
/// The immutable business command that an allocation attempt executes. A staff
/// retry reuses these values and adds only its own actor, reason and operation
/// identity. The original chooser determines the work type for a fresh
/// attempt (<see cref="AllocateIntake"/>).
/// </summary>
public sealed record IntakeAllocationCommand(
    Guid ReceiptId,
    long ExpectedReceiptVersion,
    CaseType? CaseType,
    string PrincipalCode,
    CaseCompleteness Completeness,
    Guid? StandaloneAuditEvidenceId,
    DateOnly? AcceptedInspectionDeadline);

/// <summary>
/// Whether a new staff retry of allocation is available: the latest attempt
/// failed in a way staff can retry, and the receipt is not explicitly tied to a
/// Case. The ties are the permanent creation link (<c>CaseIntakeLinks</c>) and
/// an active manual association; a reversed manual association is not one. A
/// Case made independently of the receipt is never inferred to be a tie. One
/// rule for the command, the Intake log and the Automation tools.
/// </summary>
public static class IntakeAllocationRetryRule
{
    public static bool IsAvailable(
        IntakeAllocationState? latest,
        Guid? acceptedCaseId,
        Guid? currentCaseId) =>
        latest is { CanRetry: true }
        && acceptedCaseId is null
        && currentCaseId is null;
}

public sealed record IntakeAllocationAttempt(
    Guid Id,
    Guid ReceiptId,
    IntakeAllocationAttemptKind Kind,
    IntakeAllocationAttemptStatus Status,
    IntakeAllocationCommand Command,
    ActionActor Actor,
    string OperationKey,
    string CommandHash,
    string Reason,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    IntakeAllocationFailureKind? FailureKind,
    IntakeAllocationRecoveryDisposition? RecoveryDisposition,
    string? SafeReason,
    Guid? CaseId,
    string? CaseReference,
    string? AuditReference);

public sealed record IntakeAllocationState(
    Guid AttemptId,
    IntakeAllocationProjectionStatus Status,
    CaseType? AttemptedCaseType,
    DateTimeOffset OccurredAtUtc,
    IntakeAllocationFailureKind? FailureKind = null,
    IntakeAllocationRecoveryDisposition? RecoveryDisposition = null,
    string? SafeReason = null,
    Guid? CaseId = null,
    string? CaseReference = null,
    string? AuditReference = null)
{
    public bool CanRetry =>
        Status == IntakeAllocationProjectionStatus.FailedRecoverable
        && RecoveryDisposition is IntakeAllocationRecoveryDisposition.RetryAfterCorrection
            or IntakeAllocationRecoveryDisposition.ReloadThenRetry;

    public static IntakeAllocationState FromAttempt(IntakeAllocationAttempt attempt) => new(
        attempt.Id,
        attempt.Status switch
        {
            IntakeAllocationAttemptStatus.Pending => IntakeAllocationProjectionStatus.Pending,
            IntakeAllocationAttemptStatus.Succeeded => IntakeAllocationProjectionStatus.Succeeded,
            IntakeAllocationAttemptStatus.Failed
                when attempt.RecoveryDisposition is IntakeAllocationRecoveryDisposition.RetryAfterCorrection
                    or IntakeAllocationRecoveryDisposition.ReloadThenRetry =>
                IntakeAllocationProjectionStatus.FailedRecoverable,
            IntakeAllocationAttemptStatus.Failed => IntakeAllocationProjectionStatus.FailedBlocked,
            _ => throw new InvalidOperationException(
                $"Unknown allocation-attempt status '{(int)attempt.Status}'.")
        },
        attempt.Command.CaseType,
        attempt.CompletedAtUtc ?? attempt.StartedAtUtc,
        attempt.FailureKind,
        attempt.RecoveryDisposition,
        attempt.SafeReason,
        attempt.CaseId,
        attempt.CaseReference,
        attempt.AuditReference);
}

public sealed record BeginIntakeAllocationAttempt(
    IntakeAllocationAttemptKind Kind,
    IntakeAllocationCommand Command,
    ActionActor Actor,
    string OperationKey,
    string CommandHash,
    string Reason,
    Guid? ExpectedCurrentAttemptId,
    DateTimeOffset StartedAtUtc);

public sealed record BeginIntakeAllocationResult(
    IntakeAllocationAttempt Attempt,
    bool IsReplay,
    bool IsSuppressed);

public interface IIntakeAllocationStore
{
    Task<IntakeAllocationAttempt?> GetCurrentAsync(
        Guid receiptId,
        CancellationToken cancellationToken);

    /// <summary>
    /// The receipt's attempt that is not a retry. A retry carries only a
    /// reason, so whoever made this one chose the work type.
    /// </summary>
    Task<IntakeAllocationAttempt?> GetOriginalAsync(
        Guid receiptId,
        CancellationToken cancellationToken);

    Task<BeginIntakeAllocationResult> BeginAsync(
        BeginIntakeAllocationAttempt request,
        CancellationToken cancellationToken);

    Task<IntakeAllocationAttempt> CompleteFailureAsync(
        Guid attemptId,
        IntakeAllocationFailureKind failureKind,
        IntakeAllocationRecoveryDisposition recoveryDisposition,
        string safeReason,
        DateTimeOffset completedAtUtc,
        Exception exception,
        CancellationToken cancellationToken);

    Task CancelPendingAsync(Guid attemptId, CancellationToken cancellationToken);
}

public sealed record RetryIntakeAllocationRequest(
    Guid ReceiptId,
    long ExpectedReceiptVersion,
    Guid ExpectedCurrentAttemptId,
    ActionActor Actor,
    string OperationKey,
    string Reason);

public sealed record IntakeAllocationResult(
    IntakeAllocationState State,
    bool IsReplay,
    bool IsSuppressed);

public interface IAllocateIntake
{
    /// <summary>
    /// The automatic route for <paramref name="receipt"/>, which the caller
    /// holds at its stored version: allocation expects that version and does
    /// not read the receipt again.
    /// </summary>
    Task<IntakeAllocationResult?> AttemptAutomaticAsync(
        IntakeReceipt receipt,
        Guid evaluationId,
        CancellationToken cancellationToken = default);

    Task<IntakeAllocationResult> AttemptStaffCreateAsync(
        AcceptIntakeRequest request,
        CancellationToken cancellationToken = default);

    Task<IntakeAllocationResult> RetryAsync(
        RetryIntakeAllocationRequest request,
        CancellationToken cancellationToken = default);
}

public sealed class IntakeAllocationOperationConflictException()
    : Exception("The allocation operation key was already used for different command details.");

public sealed class IntakeAllocationConcurrencyException()
    : Exception("The receipt or allocation state changed after it was loaded.");

public sealed class PrincipalUnavailableException(string? principalCode)
    : Exception($"The active principal '{principalCode}' does not exist.");

/// <summary>
/// A route other than New case or <c>pegasus_case_create</c> named the
/// standing Private customer Principal: receipt acceptance and Correct
/// principal refuse it, since a one-off's reference needs the registration
/// those routes do not carry to allocation.
/// </summary>
public sealed class OneOffCaseRouteException()
    : InvalidOperationException("A one-off case is created from New case.");

/// <summary>
/// The one Core owner for initial allocation, durable failure and reasoned
/// staff retry. Completed-work replay never calls this use case.
/// </summary>
public sealed class AllocateIntake(
    IIntakeReceiptQueries receiptQueries,
    IIntakeAllocationStore allocationStore,
    IAcceptIntake acceptIntake,
    TimeProvider timeProvider,
    IStandaloneAuditEvidenceQueries? standaloneAuditEvidenceQueries = null,
    IPrincipalSubmissionBindings? principalSubmissionBindings = null,
    IAddCaseNote? caseNotes = null) : IAllocateIntake
{
    private const string SystemActor = "system-worker:intake-processing";
    private const string StaffCreationReason = "Case created from reviewed received item.";

    /// <summary>
    /// A definitive instruction supplies its draft and the photographs retained on the receipt.
    /// Acceptance checks completeness against the Case's own accepted fields.
    /// </summary>
    public async Task<IntakeAllocationResult?> AttemptAutomaticAsync(
        IntakeReceipt receipt,
        Guid evaluationId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        // Manual upload is a proposal. No Case, PO or allocation attempt is
        // created until a staff member explicitly accepts the extracted draft.
        if (receipt.SourceIdentity.Channel == IntakeSourceChannel.ManualUpload
            || receipt.CurrentCaseId is not null || receipt.Decision != IntakeDecision.CaseCreated
            || receipt.CaseMatchDecision?.Outcome == CaseMatchOutcome.UniqueMatch)
        {
            return null;
        }

        var binding = receipt.SourceIdentity.Channel == IntakeSourceChannel.PrincipalApi
                && principalSubmissionBindings is not null
            ? await principalSubmissionBindings.FindAsync(receipt.SourceIdentity, cancellationToken)
            : null;
        // A declared instruction states its own type; an e-mail has it read by
        // the accepted route classification. Both arrive here as one CaseType.
        var caseType = binding is null
            ? receipt.MailClassificationDecision?.CaseType
            : binding.Instruction.CaseType;
        var principalCode = EstablishedPrincipalCode(receipt, binding)
            ?? throw new InvalidOperationException(
                "Automatic allocation requires an accepted principal route or a Principal submission binding.");
        if (!string.Equals(
                receipt.InstructionDraft?.SuggestedPrincipalCode,
                principalCode,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The instruction draft principal does not match the accepted principal route.");
        }
        var standaloneAuditEvidenceId = caseType == CaseType.Audit
            ? (standaloneAuditEvidenceQueries is null
                ? null
                : (await standaloneAuditEvidenceQueries.GetForReceiptAsync(receipt.Id, cancellationToken))?.Id)
            : null;
        var actor = ActionActor.SystemWorker(SystemActor);
        // The evaluation key identifies the request to allocate a definitive
        // instruction. Keep that request stable when a pending attempt resumes.
        // The draft's completeness, like the Principal's work type, belongs to
        // the effective command. Acceptance checks the Case's own fields.
        var asked = new IntakeAllocationCommand(
            receipt.Id,
            receipt.Version,
            caseType,
            principalCode,
            new CaseCompleteness(
                InstructionComplete: true,
                ImagesComplete: InstructionEvidenceImages.Select(receipt.AssetRecords).Count > 0),
            StandaloneAuditEvidenceId: standaloneAuditEvidenceId,
            receipt.InstructionDraft?.InspectionDate);
        var result = await ExecuteAsync(
            IntakeAllocationAttemptKind.Automatic,
            asked,
            ForNewAttempt(asked, receipt, automated: true),
            actor,
            $"intake-allocation:{evaluationId:N}",
            "Created automatically from a definitive authorised instruction.",
            expectedCurrentAttemptId: null,
            cancellationToken);
        if (binding is not null)
        {
            await WritePrincipalNoteAsync(binding, receipt.Id, result, cancellationToken);
        }

        return result;
    }

    /// <summary>
    /// The Principal the automatic route allocates for: the accepted mail
    /// route's Principal, or for a Principal API source the Principal its
    /// retained submission bound it to — the same binding ProcessIntake
    /// established the instruction under.
    /// </summary>
    private static string? EstablishedPrincipalCode(
        IntakeReceipt receipt,
        PrincipalSubmissionBinding? binding) =>
        EstablishedIntakePrincipal.RouteCode(receipt.MailRouteDecision)
            ?? EstablishedIntakePrincipal.Normalize(binding?.PrincipalCode);

    /// <summary>
    /// The note the Principal sent with its instruction, written onto the case it
    /// created. It is the instructing party's own words about this job, so it
    /// goes where a person's words go — the case timeline — attributed to the
    /// Principal that wrote it, and never merged into an evidence field.
    /// </summary>
    /// <remarks>
    /// Every route that creates the Case writes it: automatic allocation and a
    /// reasoned retry. No member of staff creates a Principal API
    /// submission's Case. The operation key is the receipt's, so
    /// whichever route succeeds writes the one note.
    /// </remarks>
    private async Task WritePrincipalNoteAsync(
        PrincipalSubmissionBinding binding,
        Guid receiptId,
        IntakeAllocationResult result,
        CancellationToken cancellationToken)
    {
        if (caseNotes is null
            || result.State.Status != IntakeAllocationProjectionStatus.Succeeded
            || result.State.CaseId is not { } caseId
            || string.IsNullOrWhiteSpace(binding.Instruction.Draft.Notes))
        {
            return;
        }

        await caseNotes.ExecuteAsync(
            new(
                caseId,
                ActionActor.Principal(binding.PrincipalId),
                $"principal-note:{receiptId:N}",
                binding.Instruction.Draft.Notes),
            cancellationToken);
    }

    /// <summary>
    /// The note of the Principal submission a retried Case came from, read
    /// only once the Case exists and only for a Principal API receipt.
    /// </summary>
    private async Task WritePrincipalNoteAsync(
        IntakeReceipt receipt,
        IntakeAllocationResult result,
        CancellationToken cancellationToken)
    {
        if (caseNotes is null
            || principalSubmissionBindings is null
            || result.State.Status != IntakeAllocationProjectionStatus.Succeeded
            || receipt.SourceIdentity.Channel != IntakeSourceChannel.PrincipalApi)
        {
            return;
        }

        var binding = await principalSubmissionBindings.FindAsync(receipt.SourceIdentity, cancellationToken);
        if (binding is not null)
        {
            await WritePrincipalNoteAsync(binding, receipt.Id, result, cancellationToken);
        }
    }

    /// <summary>
    /// A member of staff, or the Automation Actor, creates the Case from a
    /// received item. A Principal API submission is refused: it is accepted
    /// or rejected when it arrives.
    /// </summary>
    public async Task<IntakeAllocationResult> AttemptStaffCreateAsync(
        AcceptIntakeRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        RequireCaseworkActor(request.Actor);
        if (request.CaseType is not (CaseType.Inspection or CaseType.Audit))
        {
            throw new ArgumentOutOfRangeException(nameof(request));
        }
        var receipt = await receiptQueries.GetAsync(request.ReceiptId, cancellationToken);
        if (receipt is not null)
        {
            IntakeChannelPolicy.RequireSortableBy(request.Actor, receipt.SourceIdentity);
        }

        var asked = new IntakeAllocationCommand(
            request.ReceiptId,
            request.ExpectedVersion,
            request.CaseType,
            request.PrincipalCode.Trim().ToUpperInvariant(),
            request.Completeness,
            request.StandaloneAuditEvidenceId,
            request.AcceptedInspectionDeadline);
        return await ExecuteAsync(
            IntakeAllocationAttemptKind.StaffCreate,
            asked,
            receipt is null ? asked : ForNewAttempt(
                asked, receipt, IntakeCaseCreation.IsAutomatedCreation(request.Actor, request.OperationKey)),
            request.Actor,
            request.OperationKey,
            StaffCreationReason,
            expectedCurrentAttemptId: null,
            cancellationToken);
    }

    public async Task<IntakeAllocationResult> RetryAsync(
        RetryIntakeAllocationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        RequireCaseworkActor(request.Actor);
        ValidateReasonAndOperation(request.Reason, request.OperationKey);
        var normalizedOperationKey = request.OperationKey.Trim();
        var normalizedReason = request.Reason.Trim();
        var current = await allocationStore.GetCurrentAsync(request.ReceiptId, cancellationToken)
            ?? throw new IntakeAllocationConcurrencyException();
        if (string.Equals(current.OperationKey, normalizedOperationKey, StringComparison.Ordinal))
        {
            // Retry never supplies a type or edits the allocation command.
            // Compare its whole caller intent directly. Re-hashing a converted
            // work type would compare today's projection to yesterday's bytes.
            // Begin still fingerprints the original command once, under v1.
            if (current.Kind != IntakeAllocationAttemptKind.StaffRetry
                || current.Actor.Kind != request.Actor.Kind
                || !string.Equals(current.Actor.SubjectId, request.Actor.SubjectId, StringComparison.Ordinal)
                || !current.Actor.Roles.SetEquals(request.Actor.Roles)
                || !string.Equals(current.Reason, normalizedReason, StringComparison.Ordinal))
            {
                throw new IntakeAllocationOperationConflictException();
            }

            return new(IntakeAllocationState.FromAttempt(current), IsReplay: true, IsSuppressed: false);
        }
        if (current.Status == IntakeAllocationAttemptStatus.Succeeded)
        {
            return new(IntakeAllocationState.FromAttempt(current), IsReplay: true, IsSuppressed: true);
        }
        if (current.Status == IntakeAllocationAttemptStatus.Pending)
        {
            var recorded = await AwaitRecordedOutcomeAsync(
                new(current, IsReplay: true, IsSuppressed: true),
                cancellationToken);
            return new(
                IntakeAllocationState.FromAttempt(recorded.Attempt),
                IsReplay: true,
                IsSuppressed: true);
        }

        var receipt = await receiptQueries.GetAsync(request.ReceiptId, cancellationToken)
            ?? throw new KeyNotFoundException("The intake receipt was not found.");
        if (receipt.Version != request.ExpectedReceiptVersion)
        {
            throw new IntakeAllocationConcurrencyException();
        }

        var state = IntakeAllocationState.FromAttempt(current);
        if (current.Id != request.ExpectedCurrentAttemptId)
        {
            throw new IntakeAllocationConcurrencyException();
        }
        // A receipt tied to a Case is refused for what it is, not as a stale
        // read: reloading will not make the retry available.
        if (receipt.AcceptedCaseId is not null)
        {
            throw new IntakeReceiptBecameCaseException();
        }
        if (receipt.CurrentCaseId is not null)
        {
            throw new IntakeAssociationConflictException(IntakeAssociationMessages.AlreadyHasCase);
        }
        if (!state.CanRetry)
        {
            throw new IntakeAllocationConcurrencyException();
        }

        // The work type is whoever chose it, not who retries. A retry carries
        // only a reason, so however many have failed, the choice is still that
        // of the first attempt. The staff page keeps its choice. Automatic
        // allocation and the connector take the Principal rule.
        var original = current.Kind == IntakeAllocationAttemptKind.StaffRetry
            ? await allocationStore.GetOriginalAsync(request.ReceiptId, cancellationToken)
                ?? throw new IntakeAllocationConcurrencyException()
            : current;
        var retryCommand = WithPrincipalWorkType(
            current.Command, receipt, IntakeCaseCreation.IsAutomatedCreation(original.Actor, original.OperationKey));
        var result = await ExecuteAsync(
            IntakeAllocationAttemptKind.StaffRetry,
            retryCommand,
            retryCommand,
            request.Actor,
            request.OperationKey,
            request.Reason,
            current.Id,
            cancellationToken);
        await WritePrincipalNoteAsync(receipt, result, cancellationToken);
        return result;
    }

    /// <summary>
    /// The operation key describes what was asked. A new attempt records what the
    /// receipt supplies. A retry keeps the command the attempt already recorded.
    /// </summary>
    private static IntakeAllocationCommand ForNewAttempt(
        IntakeAllocationCommand asked,
        IntakeReceipt receipt,
        bool automated) =>
        WithPrincipalWorkType(asked, receipt, automated) with
        {
            Completeness = new CaseCompleteness(
                receipt.InstructionDraft is { } draft && InstructionDraftCompleteness.IsComplete(draft),
                asked.Completeness.ImagesComplete)
        };

    private static IntakeAllocationCommand WithPrincipalWorkType(
        IntakeAllocationCommand command,
        IntakeReceipt receipt,
        bool automated)
    {
        if (!automated || receipt.SourceIdentity.Channel == IntakeSourceChannel.PrincipalApi
            || command.CaseType is not { } requested)
        {
            return command;
        }

        var type = IntakeCaseCreation.AutomatedType(command.PrincipalCode, requested);
        // A receipt classified before the switch can still carry evidence
        // of a standalone Audit, even if the caller already chose Inspection.
        return type == CaseType.Inspection && IntakeCaseCreation.IsPch(command.PrincipalCode)
            ? command with { CaseType = type, StandaloneAuditEvidenceId = null }
            : command;
    }

    /// <param name="asked">
    /// What the caller asked for, which the operation key stands for: a
    /// redelivery replays its attempt even where the PCH rule has since changed
    /// the work type. A retry asks for no type, so it is the command recorded.
    /// </param>
    /// <param name="command">What a new attempt records and creates.</param>
    private async Task<IntakeAllocationResult> ExecuteAsync(
        IntakeAllocationAttemptKind kind,
        IntakeAllocationCommand asked,
        IntakeAllocationCommand command,
        ActionActor actor,
        string operationKey,
        string reason,
        Guid? expectedCurrentAttemptId,
        CancellationToken cancellationToken)
    {
        ValidateReasonAndOperation(reason, operationKey);
        var normalizedReason = reason.Trim();
        var normalizedOperationKey = operationKey.Trim();
        var hash = CommandHash(kind, asked, actor, normalizedOperationKey, normalizedReason);
        var begun = await allocationStore.BeginAsync(
            new(
                kind,
                command,
                actor,
                normalizedOperationKey,
                hash,
                normalizedReason,
                expectedCurrentAttemptId,
                timeProvider.GetUtcNow()),
            cancellationToken);
        if (begun.IsSuppressed
            && begun.Attempt.Status == IntakeAllocationAttemptStatus.Pending)
        {
            begun = await AwaitRecordedOutcomeAsync(begun, cancellationToken);
        }
        if (begun.IsSuppressed || begun.Attempt.Status != IntakeAllocationAttemptStatus.Pending)
        {
            return new(
                IntakeAllocationState.FromAttempt(begun.Attempt),
                begun.IsReplay,
                begun.IsSuppressed);
        }

        // A pending operation may predate the current Principal rule. Resume
        // its recorded choice, keeping the request hash tied to what was asked.
        command = begun.Attempt.Command;
        if (command.CaseType is null)
        {
            return await CompleteFailureAsync(
                begun,
                IntakeAllocationFailureKind.CaseTypeUnavailable,
                IntakeAllocationRecoveryDisposition.ManualReview,
                "The accepted case type is unavailable. Review this item before creating a case.",
                new InvalidOperationException("The persisted allocation command has no accepted case type."),
                cancellationToken);
        }
        if (string.IsNullOrWhiteSpace(command.PrincipalCode))
        {
            return await CompleteFailureAsync(
                begun,
                IntakeAllocationFailureKind.PrincipalUnavailable,
                IntakeAllocationRecoveryDisposition.RetryAfterCorrection,
                "The selected Principal is not available. Correct it in Principal administration, then retry.",
                new PrincipalUnavailableException(command.PrincipalCode),
                cancellationToken);
        }

        try
        {
            var completedAtUtc = timeProvider.GetUtcNow();
            var outcome = await acceptIntake.ExecuteAsync(
                new(
                    command.ReceiptId,
                    command.ExpectedReceiptVersion,
                    actor,
                    normalizedOperationKey,
                    command.CaseType.Value,
                    command.PrincipalCode,
                    command.Completeness,
                    command.StandaloneAuditEvidenceId,
                    command.AcceptedInspectionDeadline,
                    begun.Attempt.Id,
                    completedAtUtc),
                cancellationToken);
            var completed = begun.Attempt with
            {
                Status = IntakeAllocationAttemptStatus.Succeeded,
                CompletedAtUtc = completedAtUtc,
                CaseId = outcome.Identity.CaseId,
                CaseReference = outcome.Identity.Reference,
                AuditReference = outcome.Identity.AuditReference
            };
            return new(IntakeAllocationState.FromAttempt(completed), begun.IsReplay, false);
        }
        catch (OperationCanceledException)
        {
            await allocationStore.CancelPendingAsync(begun.Attempt.Id, CancellationToken.None);
            throw;
        }
        catch (Exception exception) when (exception is IntakeReceiptBecameCaseException
            or IntakeAssociationConflictException)
        {
            // The receipt was tied to a Case after this retry began: nothing
            // was attempted, so no failed attempt is recorded for it.
            await allocationStore.CancelPendingAsync(begun.Attempt.Id, CancellationToken.None);
            throw;
        }
        catch (Exception exception)
        {
            var failure = Classify(exception);
            return await CompleteFailureAsync(
                begun,
                failure.Kind,
                failure.Disposition,
                failure.SafeReason,
                exception,
                cancellationToken);
        }
    }

    private async Task<BeginIntakeAllocationResult> AwaitRecordedOutcomeAsync(
        BeginIntakeAllocationResult begun,
        CancellationToken cancellationToken)
    {
        // A concurrent request never invokes acceptance. It waits only for the
        // already-owned durable attempt to publish its recorded outcome, so
        // parallel staff retries converge on the same Case identity. The
        // window is bounded but generous (ten seconds): a one-second budget
        // returned Pending to the concurrent caller whenever allocation ran
        // slowly under load, which is the divergence this wait
        // exists to prevent. Still Pending after the window is reported
        // honestly.
        for (var poll = 0; poll < 100; poll++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
            var current = await allocationStore.GetCurrentAsync(
                begun.Attempt.ReceiptId,
                cancellationToken);
            if (current is not null
                && current.Status != IntakeAllocationAttemptStatus.Pending)
            {
                return new(current, IsReplay: true, IsSuppressed: true);
            }
        }

        return begun;
    }

    private async Task<IntakeAllocationResult> CompleteFailureAsync(
        BeginIntakeAllocationResult begun,
        IntakeAllocationFailureKind kind,
        IntakeAllocationRecoveryDisposition disposition,
        string safeReason,
        Exception exception,
        CancellationToken cancellationToken)
    {
        var completed = await allocationStore.CompleteFailureAsync(
            begun.Attempt.Id,
            kind,
            disposition,
            safeReason,
            timeProvider.GetUtcNow(),
            exception,
            cancellationToken);
        return new(IntakeAllocationState.FromAttempt(completed), begun.IsReplay, false);
    }

    private static (IntakeAllocationFailureKind Kind,
        IntakeAllocationRecoveryDisposition Disposition,
        string SafeReason) Classify(Exception exception) => exception switch
    {
        PrincipalUnavailableException => (
            IntakeAllocationFailureKind.PrincipalUnavailable,
            IntakeAllocationRecoveryDisposition.RetryAfterCorrection,
            "The selected Principal is not available. Correct it in Principal administration, then retry."),
        // The standing Private customer record is not a route for a received
        // item: the Principal is corrected and the item retried, or
        // the one-off is created from New case and the message linked after.
        OneOffCaseRouteException oneOff => (
            IntakeAllocationFailureKind.PrincipalUnavailable,
            IntakeAllocationRecoveryDisposition.RetryAfterCorrection,
            oneOff.Message),
        IntakeVersionConflictException or IntakeAllocationConcurrencyException => (
            IntakeAllocationFailureKind.ConcurrencyConflict,
            IntakeAllocationRecoveryDisposition.ReloadThenRetry,
            "The receipt or allocation state changed. Reload it before retrying."),
        // An unclassified fault used to be terminal, which left an
        // automatic standalone Audit with no route back to its retained
        // evidence: an Audit created by hand starts without that evidence. It
        // is therefore a reasoned staff retry of the same immutable command,
        // which re-runs the retained evidence path.
        _ => (
            IntakeAllocationFailureKind.Unexpected,
            IntakeAllocationRecoveryDisposition.ReloadThenRetry,
            "The case could not be created. No reference was allocated."),
    };

    private static void ValidateReasonAndOperation(string reason, string operationKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        ArgumentException.ThrowIfNullOrWhiteSpace(operationKey);
        if (reason.Trim().Length > 500)
        {
            throw new ArgumentException("The allocation reason must be 500 characters or fewer.", nameof(reason));
        }
        if (operationKey.Trim().Length > 100)
        {
            throw new ArgumentException("The allocation operation key must be 100 characters or fewer.", nameof(operationKey));
        }
    }

    /// <summary>
    /// A staff create or retry is casework: a member of staff holding a
    /// casework role, or the Automation Actor, which holds casework without
    /// staff roles.
    /// </summary>
    private static void RequireCaseworkActor(ActionActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        if (actor.Kind == ActorKind.Staff
            && !actor.Roles.Any(role => role is StaffRole.Administrator
                or StaffRole.Engineer
                or StaffRole.User))
        {
            throw new StaffAuthorizationException(StaffAccessRight.PerformCasework);
        }
    }

    private static string CommandHash(
        IntakeAllocationAttemptKind kind,
        IntakeAllocationCommand command,
        ActionActor actor,
        string operationKey,
        string reason)
    {
        var material = JsonSerializer.Serialize(new
        {
            SchemaVersion = 1,
            Kind = kind.ToString(),
            Command = command,
            ActorKind = actor.Kind.ToString(),
            actor.SubjectId,
            Roles = actor.Roles.OrderBy(role => role).Select(role => role.ToString()),
            OperationKey = operationKey,
            Reason = reason
        });
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
    }
}
