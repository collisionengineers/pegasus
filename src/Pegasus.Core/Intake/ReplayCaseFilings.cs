namespace Pegasus.Core.Intake;

public sealed record ReplayCaseFilingsResult(
    int Candidates,
    int Filed,
    int Failures,
    int Exhausted);

/// <summary>
/// One receipt actively associated with a Case whose filing has not completed
/// there, as the store's page returns it.
/// </summary>
/// <param name="LinkedAtUtc">When the active association was made. With <paramref name="ReceiptId"/> it orders the pages.</param>
/// <param name="AssociationVersion">The association's version, which every unlink and relink advances; it keys this association's replay history.</param>
/// <param name="IntakeVersion">The receipt's version, recorded on its replay history.</param>
/// <param name="FailedAttempts">The <c>replay_failed</c> rows recorded for this receipt and Case since <paramref name="LinkedAtUtc"/>.</param>
/// <param name="LastFailedAtUtc">When the latest of those was recorded.</param>
/// <param name="PlannedOccurrences">How many files this receipt's filing plan for this Case names; zero without one.</param>
/// <param name="RecordedOccurrences">How many of those are already recorded on the Case. One since removed from the Case still counts: nothing is left to file for it.</param>
/// <param name="PendingOccurrences">How many of those still wait for custody. One since removed from the Case does not.</param>
public sealed record CaseFilingReplayCandidate(
    Guid ReceiptId,
    Guid CaseId,
    DateTimeOffset LinkedAtUtc,
    long AssociationVersion,
    long IntakeVersion,
    int FailedAttempts,
    DateTimeOffset? LastFailedAtUtc,
    int PlannedOccurrences,
    int RecordedOccurrences,
    int PendingOccurrences,
    bool TerminalFailure = false);

/// <summary>The last candidate of the previous page; the next page starts strictly after it.</summary>
public sealed record CaseFilingReplayCursor(DateTimeOffset LinkedAtUtc, Guid ReceiptId);

public enum CaseFilingReplayEvent
{
    /// <summary>An attempt failed with a fault worth retrying; it is tried again after its delay.</summary>
    Failed,

    /// <summary>No further attempt is made for this association.</summary>
    Exhausted
}

/// <param name="Attempt">The attempt that failed, counted from one for this association.</param>
/// <param name="FailureCode">The failure code, recorded as the row's reason.</param>
public sealed record CaseFilingReplayRecord(
    CaseFilingReplayCandidate Candidate,
    CaseFilingReplayEvent Kind,
    int Attempt,
    string FailureCode,
    DateTimeOffset OccurredAtUtc)
{
    public string OperationKey => Kind == CaseFilingReplayEvent.Exhausted
        ? $"intake-replay-exhausted:{Candidate.ReceiptId:N}:{Candidate.CaseId:N}:{Candidate.AssociationVersion}"
        : $"intake-replay-failed:{Candidate.ReceiptId:N}:{Candidate.CaseId:N}:{Candidate.AssociationVersion}:{Attempt}";
}

/// <summary>The store <see cref="ReplayCaseFilings"/> pages and records through.</summary>
public interface ICaseFilingReplayStore
{
    Task ReleaseExpiredImagesAsync(DateTimeOffset cutoff, DateTimeOffset now, int maximumItems,
        CancellationToken cancellationToken);

    Task ResolveFailedImageMovesAsync(DateTimeOffset now, int maximumItems, Action<Guid, Exception> onFailure,
        CancellationToken cancellationToken);

    /// <summary>
    /// One page of up to <paramref name="maximumItems"/> receipts, excluding
    /// failed intakes linked to Cases whose filing is held, strictly after <paramref name="after"/> in
    /// (<c>LinkedAtUtc</c>, receipt) order: each actively associated with a
    /// Case <see cref="CaseFilingTargetRule"/> answers Current for, with a
    /// completed evaluation and a retained source the filer can file, not a
    /// discarded group's member, and with
    /// neither a completed filing on that Case nor a <c>replay_exhausted</c>
    /// row since the association was made. A pipeline association made at or
    /// before <paramref name="systemAssociationCutoff"/> is not listed; a
    /// member of staff's is listed until it files. The store may leave one
    /// that became due without a new link to a later sweep, up to 15 minutes
    /// on; one already listed, one newly linked and a pipeline association
    /// inside its window are always listed. Each candidate carries its
    /// plan's counts, read for the whole page at once. The store reads no
    /// clock of its own.
    /// </summary>
    /// <param name="systemAssociationCutoff">The latest association whose replay window has closed, from the store's clock (<see cref="IntakeEscapeWindow.LatestClosedStartAsync"/>).</param>
    Task<IReadOnlyList<CaseFilingReplayCandidate>> ListDueAsync(
        CaseFilingReplayCursor? after,
        DateTimeOffset systemAssociationCutoff,
        int maximumItems,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<CaseFilingReplayCandidate>> ListFailedForStagedReceiptAsync(
        Guid stagedReceiptId,
        DateTimeOffset systemAssociationCutoff,
        CancellationToken cancellationToken);

    /// <summary>Records one replay history row; a row already recorded under its operation key counts as recorded.</summary>
    Task RecordAsync(
        CaseFilingReplayRecord entry,
        CancellationToken cancellationToken);

    Task RecordFileFailureAsync(
        CaseFilingReplayCandidate candidate,
        Guid assetId,
        string failureCode,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken);
}

/// <summary>
/// Files the retained evidence of a receipt that is associated with a Case
/// but whose filing did not complete in the receipt's own processing pass,
/// such as one that failed or one linked by staff afterwards. It calls the
/// filer (<see cref="PromoteAssociatedIntakeCaseEvidence"/>) directly; the
/// receipt's other replay steps already ran.
/// </summary>
/// <remarks>
/// A pipeline association is filed only inside the replay window the
/// grouped-image sweep already has, two hours from the association; after it
/// the mail stays No Case Found for a person. A member of staff's association
/// has no window. No filing waits for a Case editor.
/// <para>
/// Each attempt that fails with a fault worth retrying records a
/// <c>replay_failed</c> row and is tried again after the live filing path's
/// delay for that attempt (<see cref="ProcessQueuedIntake.RetryDelays"/>); the
/// fifth attempt, or any other fault at once, records <c>replay_exhausted</c>
/// and no further attempt is made for that association. The receipt's work
/// item is never written, so it stays completed or failed and a later replay
/// of the receipt, a staff link's included, still runs. A set whose
/// planned files are all recorded with one still waiting for custody is
/// <c>ReconcilePendingArtifactCustody</c>'s.
/// </para>
/// <para>
/// Every failed attempt, and an unexpected fault that ends the sweep, is
/// written once to the failure log with its causes before its history is
/// recorded; a cancelled sweep and an attempt that files write nothing.
/// </para>
/// </remarks>
public sealed class ReplayCaseFilings(
    ICaseFilingReplayStore store,
    IIntakeReceiptQueries receiptQueries,
    PromoteAssociatedIntakeCaseEvidence filer,
    TimeProvider timeProvider,
    IIntakeStoreClock storeClock,
    IIntakeProcessingFailureLog? failureLog = null)
{
    /// <summary>The attempts one association gets: the live filing path's own bound.</summary>
    public static int MaximumAttempts => ProcessQueuedIntake.RetryDelays.Length;

    // A separate reconciliation step. Listing or replaying a receipt never
    // waits for a remote folder check on an unrelated merge.
    public Task ResolveFailedImageMovesAsync(int maximumItems, Action<Guid, Exception> onFailure,
        CancellationToken cancellationToken) =>
        store.ResolveFailedImageMovesAsync(timeProvider.GetUtcNow(), maximumItems, onFailure, cancellationToken);

    public async Task<ReplayCaseFilingsResult> ExecuteAsync(
        int maximumItems,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumItems);
        var nowUtc = timeProvider.GetUtcNow();
        var due = await ListDueAsync(maximumItems, nowUtc, cancellationToken);
        return await FileAsync(due, nowUtc, cancellationToken);
    }

    public async Task<ReplayCaseFilingsResult> ExecuteForStagedReceiptAsync(
        Guid stagedReceiptId,
        CancellationToken cancellationToken = default)
    {
        var nowUtc = timeProvider.GetUtcNow();
        var cutoff = await IntakeEscapeWindow.LatestClosedStartAsync(storeClock, cancellationToken);
        var candidates = await store.ListFailedForStagedReceiptAsync(stagedReceiptId, cutoff, cancellationToken);
        return await FileAsync(candidates.Where(candidate => IsDue(candidate, nowUtc)).ToArray(), nowUtc, cancellationToken);
    }

    /// <summary>
    /// A diagnostic that cannot be written does not change how the attempt
    /// settles, as for queued processing's own failure log.
    /// </summary>
    private void LogFailure(
        CaseFilingReplayCandidate candidate,
        int attempt,
        string failureCode,
        bool terminal,
        CaseFilingFailureCause[] causes)
    {
        try
        {
            failureLog?.CaseFilingFailure(
                candidate.ReceiptId, candidate.CaseId, candidate.AssociationVersion,
                attempt, MaximumAttempts, failureCode, terminal, causes);
        }
        catch (Exception)
        {
        }
    }

    private async Task<ReplayCaseFilingsResult> FileAsync(
        IReadOnlyList<CaseFilingReplayCandidate> due,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var filed = 0;
        var failures = 0;
        var exhausted = 0;
        foreach (var candidate in due)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attempt = candidate.FailedAttempts + 1;
            CaseFilingReplayRecord? failure = null;
            CaseFilingFailureCause[] causes = [];
            IReadOnlyList<CaseEvidenceFileFailure> fileFailures = [];
            try
            {
                var receipt = await receiptQueries.GetAsync(candidate.ReceiptId, cancellationToken);
                if (receipt is null || receipt.CurrentCaseId != candidate.CaseId)
                {
                    // Unlinked or relinked since the page was read.
                    continue;
                }

                var outcome = await filer.ExecuteAsync(receipt,
                    candidate.TerminalFailure ? candidate.AssociationVersion : null,
                    cancellationToken);
                if (outcome == AutomaticCaseEvidencePromotionOutcome.Failed)
                {
                    // A stored terminal custody state: retrying cannot change it.
                    // No exception raised it, so the diagnostic names its code alone.
                    failure = new(candidate, CaseFilingReplayEvent.Exhausted, attempt, "case_custody_failed", nowUtc);
                    causes = [new(null, failure.FailureCode, null)];
                }
                else if (outcome is AutomaticCaseEvidencePromotionOutcome.Pending
                    or AutomaticCaseEvidencePromotionOutcome.Confirmed)
                {
                    filed++;
                }

                // NotApplicable filed nothing, so it is not counted as filed.
            }
            catch (CaseEvidenceFileFailuresException exception)
            {
                // Each file's own failure is recorded after the attempt's one
                // diagnostic, which names every file's cause.
                fileFailures = exception.Failures;
                causes = exception.Failures
                    .Select(item => new CaseFilingFailureCause(item.AssetId, item.FailureCode, item.Cause))
                    .ToArray();
                var retryable = exception.Failures.Any(item => item.FailureCode is "artifact_read_failure" or "intake_processing_failure");
                var code = exception.Failures.Any(item => item.FailureCode == "intake_processing_failure")
                    ? "intake_processing_failure"
                    : retryable ? "artifact_read_failure" : "artifact_integrity_failure";
                var terminal = !retryable || attempt >= MaximumAttempts;
                failure = new(candidate,
                    terminal ? CaseFilingReplayEvent.Exhausted : CaseFilingReplayEvent.Failed,
                    attempt, code, nowUtc);
            }
            catch (Exception exception) when (IntakeExceptionPolicy.IsTransientFailure(exception))
            {
                failure = new(
                    candidate,
                    attempt >= MaximumAttempts ? CaseFilingReplayEvent.Exhausted : CaseFilingReplayEvent.Failed,
                    attempt,
                    ProcessQueuedIntake.TransientFailureCode(exception),
                    nowUtc);
                causes = [new(null, failure.FailureCode, exception)];
            }
            catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
            {
                failure = new(
                    candidate,
                    CaseFilingReplayEvent.Exhausted,
                    attempt,
                    TerminalReplayFailureCode(exception),
                    nowUtc);
                causes = [new(null, failure.FailureCode, exception)];
            }
            catch (Exception exception)
                when (!(exception is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                // A fault the sweep does not settle ends it; it is named first.
                const string unexpectedCode = "unexpected_intake_processing_failure";
                LogFailure(candidate, attempt, unexpectedCode, terminal: true,
                    [new(null, unexpectedCode, exception)]);
                throw;
            }

            if (failure is not null)
            {
                LogFailure(candidate, attempt, failure.FailureCode,
                    terminal: failure.Kind == CaseFilingReplayEvent.Exhausted, causes);
                foreach (var fileFailure in fileFailures)
                {
                    await store.RecordFileFailureAsync(
                        candidate, fileFailure.AssetId, fileFailure.FailureCode, nowUtc, cancellationToken);
                }

                failures++;
                if (failure.Kind == CaseFilingReplayEvent.Exhausted)
                {
                    exhausted++;
                }

                await store.RecordAsync(failure, cancellationToken);
            }
        }

        return new(due.Count, filed, failures, exhausted);
    }

    /// <summary>
    /// The failure code a replay records for a fault that will not clear on
    /// retry. A known bad input keeps the live path's own code; anything else
    /// is the unexpected processing failure.
    /// </summary>
    internal static string TerminalReplayFailureCode(Exception exception) =>
        ProcessQueuedIntake.TerminalInputFailureCode(exception) ?? "unexpected_intake_processing_failure";

    /// <summary>
    /// Whether a listed candidate is attempted now: not a set custody
    /// reconciliation owns, and past the live path's delay after its last
    /// failed attempt.
    /// </summary>
    internal static bool IsDue(CaseFilingReplayCandidate candidate, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (candidate.PlannedOccurrences > 0
            && candidate.RecordedOccurrences == candidate.PlannedOccurrences
            && candidate.PendingOccurrences > 0)
        {
            return false;
        }

        if (candidate.FailedAttempts == 0 || candidate.LastFailedAtUtc is not { } lastFailedAtUtc)
        {
            return true;
        }

        var delays = ProcessQueuedIntake.RetryDelays;
        return nowUtc >= lastFailedAtUtc + delays[Math.Min(candidate.FailedAttempts, delays.Length) - 1];
    }

    /// <summary>
    /// Pages from the oldest association until <paramref name="maximumItems"/>
    /// candidates are due or the listing ends; one page has a bounded number
    /// of statements whatever the backlog.
    /// </summary>
    private async Task<IReadOnlyList<CaseFilingReplayCandidate>> ListDueAsync(
        int maximumItems,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var due = new List<CaseFilingReplayCandidate>();
        var systemAssociationCutoff = await IntakeEscapeWindow.LatestClosedStartAsync(
            storeClock, cancellationToken);
        await store.ReleaseExpiredImagesAsync(systemAssociationCutoff, nowUtc, maximumItems, cancellationToken);
        CaseFilingReplayCursor? cursor = null;
        while (true)
        {
            var page = await store.ListDueAsync(
                cursor, systemAssociationCutoff, maximumItems, cancellationToken);
            foreach (var candidate in page)
            {
                if (IsDue(candidate, nowUtc))
                {
                    due.Add(candidate);
                    if (due.Count == maximumItems)
                    {
                        return due;
                    }
                }
            }

            if (page.Count < maximumItems)
            {
                return due;
            }

            cursor = new(page[^1].LinkedAtUtc, page[^1].ReceiptId);
        }
    }
}
