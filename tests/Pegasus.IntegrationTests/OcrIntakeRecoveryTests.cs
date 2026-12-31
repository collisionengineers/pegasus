using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Cases;
using Pegasus.Core.Custody;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.ThirdPartyReports;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Authentication;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Page-restricted OCR against the real durable store, the real migration and a
/// real retained intake asset or Case document.
///
/// The provider is a structural fake — no genuine OCR output exists on this
/// machine and none is invented as evidence — but everything that decides
/// whether an outage costs the business a duplicate reading is real here: the
/// operation row, its version, its unique operation key, and the order the
/// writes happen in.
///
/// The existing offline composition supplies the metadata query and verified
/// logical content reader. No provider call or genuine OCR acceptance is claimed.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class OcrIntakeRecoveryTests
{
    private const string ScanLikeBody =
        "Please see the attached instruction. The pages are scans.\r\n";

    /// <summary>
    /// The structural fake's page text carries a report signature, so the one
    /// thing OCR completion always does — record the text as a report reading —
    /// has a row to show for it. No genuine OCR output is claimed.
    /// </summary>
    private const string SyntheticReportPage =
        "SYNTHETIC PAGE\nEngineer Repairable Report\nReg No: LD71JHJ\nConnexus Vehicle Assessors";

    [Fact]
    public async Task ASubmittedOperationCompletesOnceAndReadsTheReportOnce()
    {
        await using var harness = await Harness.CreateAsync();
        harness.Provider.OnAnalyze = () => Harness.Completed([1]);

        await harness.ExecuteAsync();

        var operation = await harness.ReadAsync();
        Assert.Equal(IntakeOcrState.Completed, operation.State);
        Assert.Equal("provider-op-1", operation.ProviderOperationId);
        Assert.Equal("response-hash-1", operation.ResponseSha256);
        Assert.Equal([1], operation.PageResults.Select(page => page.Number));
        Assert.Equal(SyntheticReportPage, Assert.Single(operation.PageResults).Text);
        Assert.NotNull(operation.Result);
        Assert.Equal(IntakeOcrState.Completed, operation.Result.State);
        Assert.Equal(IntakeOcrProviderIdentity.Provider, operation.Result.Provider);
        Assert.Equal(IntakeOcrProviderIdentity.ModelId, operation.Result.ModelId);
        Assert.Equal(IntakeOcrProviderIdentity.ApiVersion, operation.Result.ApiVersion);
        Assert.Equal("provider-op-1", operation.Result.ProviderOperationId);
        Assert.Equal("response-hash-1", operation.Result.ResponseSha256);
        Assert.Equal([1], operation.Result.PageResults.Select(page => page.Number));
        // The fixture receipt is not waiting for OCR (it is NeedsSorting with a
        // hand-seeded operation), so it is not evaluated again; the OCR text is
        // recorded as the report reading, once.
        Assert.Equal(0, await harness.CountReevaluationsAsync());
        Assert.NotNull(await harness.ReadReportReadingAsync());

        var workItem = await harness.ReadWorkItemAsync();
        Assert.NotNull(workItem);
        Assert.Equal(ExternalWorkStatePersistence.Completed, workItem.State);
        Assert.Equal(ExternalWorkKinds.IntakeOcr, workItem.Kind);
        Assert.Equal(harness.Request.OperationKey, workItem.OperationKey);
        Assert.NotNull(workItem.CompletedAtUtc);
        Assert.Equal("provider-op-1", workItem.ExternalReceipt);
    }

    [Fact]
    public async Task ARedeliveredMessageFindsOneDurableOperationAndCausesNoSecondSideEffect()
    {
        await using var harness = await Harness.CreateAsync();
        harness.Provider.OnAnalyze = () => Harness.Completed([1]);

        await harness.ExecuteAsync();
        await harness.ExecuteAsync();
        await harness.ExecuteAsync();

        Assert.Equal(1, harness.Provider.Analyses);
        Assert.Equal(0, harness.Provider.Reconciliations);
        // The fixture receipt is not waiting for OCR (it is NeedsSorting with a
        // hand-seeded operation), so it is not evaluated again; the OCR text is
        // recorded as the report reading, once.
        Assert.Equal(0, await harness.CountReevaluationsAsync());
        Assert.NotNull(await harness.ReadReportReadingAsync());
        Assert.Equal(1, await harness.CountOperationsAsync());
    }

    [Fact]
    public async Task RetainedOutputKeepsExternalWorkPendingUntilAnalysisIsApplied()
    {
        await using var harness = await Harness.CreateAsync();
        var pending = await harness.ReadAsync();
        await harness.Store.CompleteAsync(pending.Id, pending.Version, Harness.Completed([1]), CancellationToken.None);
        var retained = await harness.ReadAsync();
        Assert.Equal(IntakeOcrState.Completed, retained.State);
        Assert.False(retained.AnalysisCompleted);
        Assert.Equal(ExternalWorkStatePersistence.Pending, (await harness.ReadWorkItemAsync())!.State);
        Assert.Null((await harness.ReadWorkItemAsync())!.CompletedAtUtc);

        // A new delivery after a crash uses the SQL-retained output only.
        await harness.ExecuteAsync();
        Assert.True((await harness.ReadAsync()).AnalysisCompleted);
        Assert.Equal(ExternalWorkStatePersistence.Completed, (await harness.ReadWorkItemAsync())!.State);
        // The fixture receipt is not waiting for OCR (it is NeedsSorting with a
        // hand-seeded operation), so it is not evaluated again; the OCR text is
        // recorded as the report reading, once.
        Assert.Equal(0, await harness.CountReevaluationsAsync());
        Assert.NotNull(await harness.ReadReportReadingAsync());
        Assert.Equal(0, harness.Provider.Analyses);
        Assert.Equal(0, harness.Provider.Reconciliations);
    }

    [Fact]
    public async Task ABeginRepeatedUnderTheSameKeyReturnsTheRecordedOperationRatherThanASecondOne()
    {
        await using var harness = await Harness.CreateAsync();

        var again = await harness.Store.BeginAsync(
            harness.WorkItemId,
            harness.Request,
            CancellationToken.None);

        Assert.Equal(harness.WorkItemId, again.Id);
        Assert.Equal(1, await harness.CountOperationsAsync());

        var workItem = await harness.ReadWorkItemAsync();
        Assert.NotNull(workItem);
        Assert.Equal(ExternalWorkStatePersistence.Pending, workItem.State);
        Assert.Equal(ExternalWorkKinds.IntakeOcr, workItem.Kind);
        Assert.Equal(harness.Request.OperationKey, workItem.OperationKey);
    }

    [Fact]
    public async Task TheSameKeyForADifferentSourceIsRefusedRatherThanOverwritten()
    {
        await using var harness = await Harness.CreateAsync();

        await Assert.ThrowsAsync<IntakeOcrOperationConflictException>(() =>
            harness.Store.BeginAsync(
                Guid.NewGuid(),
                harness.Request with { QualifiedPages = [1, 2] },
                CancellationToken.None));
        Assert.Equal(1, await harness.CountOperationsAsync());
    }

    [Fact]
    public async Task ABeginRepeatedWhenPairedWorkItemIsMissingThrowsInvalidOperationException()
    {
        await using var harness = await Harness.CreateAsync();

        await using (var context = await harness.ContextFactory.CreateDbContextAsync())
        {
            var workItem = await context.Set<ExternalWorkItemEntity>()
                .SingleAsync(w => w.Id == harness.WorkItemId);
            context.Set<ExternalWorkItemEntity>().Remove(workItem);
            await context.SaveChangesAsync();
        }

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.Store.BeginAsync(
                harness.WorkItemId,
                harness.Request,
                CancellationToken.None));

        Assert.Contains("paired external work item row does not exist", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AnUpdateWhenPairedWorkItemIsMissingThrowsInvalidOperationExceptionAndMutatesNothing()
    {
        await using var harness = await Harness.CreateAsync();
        var initial = await harness.ReadAsync();

        await using (var context = await harness.ContextFactory.CreateDbContextAsync())
        {
            var workItem = await context.Set<ExternalWorkItemEntity>()
                .SingleAsync(w => w.Id == harness.WorkItemId);
            context.Set<ExternalWorkItemEntity>().Remove(workItem);
            await context.SaveChangesAsync();
        }

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.Store.RecordSubmitAttemptAsync(
                harness.WorkItemId,
                initial.Version,
                DateTimeOffset.UtcNow,
                CancellationToken.None));

        Assert.Contains("paired external work item row does not exist", exception.Message, StringComparison.OrdinalIgnoreCase);

        var unchanged = await harness.ReadAsync();
        Assert.Equal(initial.Version, unchanged.Version);
        Assert.Equal(initial.State, unchanged.State);
    }

    [Fact]
    public async Task AHostThatDiedAfterSubmittingLeavesAnOperationThatIsLookedUpAndNotResent()
    {
        await using var harness = await Harness.CreateAsync();

        // The first attempt reaches the provider, which names the operation, and
        // then the wait ends without an answer — a restart, or a bounded attempt
        // running out.
        harness.Provider.OnAnalyze = () => new IntakeOcrResult(
            IntakeOcrState.Unknown,
            IntakeOcrProviderIdentity.Provider,
            IntakeOcrProviderIdentity.ModelId,
            IntakeOcrProviderIdentity.ApiVersion,
            "provider-op-1",
            Failure: new("ocr_operation_pending", "the attempt ended first", Retryable: true));
        await harness.ExecuteAsync();

        var afterRestart = await harness.ReadAsync();
        Assert.Equal("provider-op-1", afterRestart.ProviderOperationId);

        harness.Provider.OnReconcile = () => Harness.Completed([1]);
        await harness.ExecuteAsync();

        Assert.Equal(IntakeOcrState.Completed, (await harness.ReadAsync()).State);
        Assert.Equal(1, harness.Provider.Analyses);
        Assert.Equal(1, harness.Provider.Reconciliations);
        // The fixture receipt is not waiting for OCR (it is NeedsSorting with a
        // hand-seeded operation), so it is not evaluated again; the OCR text is
        // recorded as the report reading, once.
        Assert.Equal(0, await harness.CountReevaluationsAsync());
        Assert.NotNull(await harness.ReadReportReadingAsync());
    }

    [Fact]
    public async Task AnAmbiguousOperationLookupLeavesTheOperationRecordedAndUnrepeated()
    {
        await using var harness = await Harness.CreateAsync();
        harness.Provider.OnAnalyze = () => throw new HttpRequestException("connection reset");

        await harness.ExecuteAsync();

        // Nothing named the operation and nothing knows whether it ran. It waits
        // for a person rather than being tried again on a timer.
        var operation = await harness.ReadAsync();
        Assert.Equal(IntakeOcrState.Unknown, operation.State);
        Assert.Null(operation.RetryAtUtc);
        Assert.Null(operation.ProviderOperationId);

        await harness.ExecuteAsync();

        var afterSecondDelivery = await harness.ReadAsync();
        Assert.Equal(IntakeOcrState.Unknown, afterSecondDelivery.State);
        Assert.Equal(1, harness.Provider.Analyses);
        Assert.Equal(0, await harness.CountReevaluationsAsync());

        var workItem = await harness.ReadWorkItemAsync();
        Assert.NotNull(workItem);
        Assert.Equal(ExternalWorkStatePersistence.Failed, workItem.State);
        Assert.Equal(harness.Request.OperationKey, workItem.OperationKey);
    }

    [Fact]
    public async Task AThrottledAttemptIsScheduledForARetryThatCountsTowardsTheCap()
    {
        await using var harness = await Harness.CreateAsync();
        harness.Provider.OnAnalyze = () => new IntakeOcrResult(
            IntakeOcrState.Failed,
            IntakeOcrProviderIdentity.Provider,
            IntakeOcrProviderIdentity.ModelId,
            IntakeOcrProviderIdentity.ApiVersion,
            Failure: new("ocr_provider_unavailable", "throttled", Retryable: true));

        await harness.ExecuteAsync();
        var first = await harness.ReadAsync();
        var workAfterFirst = await harness.ReadWorkItemAsync();
        Assert.NotNull(workAfterFirst);
        Assert.Equal(ExternalWorkStatePersistence.Pending, workAfterFirst.State);
        Assert.Equal(first.RetryAtUtc, workAfterFirst.DueAtUtc);
        Assert.Equal(1, workAfterFirst.AttemptCount);

        await harness.ExecuteAsync();
        var second = await harness.ReadAsync();
        var workAfterSecond = await harness.ReadWorkItemAsync();

        Assert.Equal(IntakeOcrState.RetryScheduled, first.State);
        Assert.Equal(1, first.AttemptCount);
        Assert.Equal(IntakeOcrState.RetryScheduled, second.State);
        Assert.Equal(2, second.AttemptCount);
        Assert.NotNull(second.RetryAtUtc);
        Assert.NotNull(workAfterSecond);
        Assert.Equal(ExternalWorkStatePersistence.Pending, workAfterSecond.State);
        Assert.Equal(second.RetryAtUtc, workAfterSecond.DueAtUtc);
        Assert.Equal(2, workAfterSecond.AttemptCount);
        // A safe retry did resend, because the provider refused the submission
        // outright: nothing was read, so nothing can be read twice.
        Assert.Equal(2, harness.Provider.Analyses);
        Assert.Equal(0, await harness.CountReevaluationsAsync());
    }

    [Fact]
    public async Task AResponseThatFailsClosedStoresNoPageOutputAndCreatesNoCandidate()
    {
        await using var harness = await Harness.CreateAsync();
        harness.Provider.OnAnalyze = () => Harness.Completed([1, 4]);

        await harness.ExecuteAsync();

        var operation = await harness.ReadAsync();
        Assert.Equal(IntakeOcrState.Failed, operation.State);
        Assert.Contains("ocr_pages_unexpected", operation.LastError, StringComparison.Ordinal);
        Assert.Null(operation.ResponseSha256);
        Assert.Empty(operation.PageResults);
        Assert.Equal(0, await harness.CountReevaluationsAsync());
    }

    [Fact]
    public async Task AStaleWriterLosesRatherThanOverwritingTheRecordedOutcome()
    {
        await using var harness = await Harness.CreateAsync();
        var stale = await harness.ReadAsync();
        harness.Provider.OnAnalyze = () => Harness.Completed([1]);

        await harness.ExecuteAsync();

        await Assert.ThrowsAsync<IntakeOcrOperationConflictException>(() =>
            harness.Store.RecordOutcomeAsync(
                stale.Id,
                stale.Version,
                IntakeOcrState.Failed,
                new("ocr_response_malformed", "a second worker's answer", Retryable: false),
                retryAtUtc: null,
                CancellationToken.None));
        Assert.Equal(IntakeOcrState.Completed, (await harness.ReadAsync()).State);
    }

    /// <summary>
    /// Each attempt's cause is kept, oldest first: a source neither in custody
    /// nor held by intake apart from one that did not match, then a refusal by
    /// the provider. A person's Retry OCR and the completion that follows keep
    /// them, and the source was asked for without waiting for custody each time.
    /// </summary>
    [Fact]
    public async Task EachAttemptsCauseIsKeptInOrderThroughARetryAndTheCompletion()
    {
        await using var harness = await Harness.CreateAsync();
        harness.Documents.Faults.Enqueue(new IntakeCustodyUnavailableException("pending custody, no retained copy"));
        harness.Documents.Faults.Enqueue(new InvalidDataException("retained copy does not match"));

        await harness.ExecuteAsync();
        await harness.ExecuteAsync();
        Assert.Equal(0, harness.Provider.Analyses);
        harness.Provider.OnAnalyze = () => new IntakeOcrResult(
            IntakeOcrState.Failed,
            IntakeOcrProviderIdentity.Provider,
            IntakeOcrProviderIdentity.ModelId,
            IntakeOcrProviderIdentity.ApiVersion,
            Failure: new("ocr_provider_refused", "refused", Retryable: false));
        await harness.ExecuteAsync();
        Assert.Equal(IntakeOcrState.Failed, (await harness.ReadAsync()).State);

        await harness.RequeueForStaffRetryAsync();
        harness.Provider.OnAnalyze = () => Harness.Completed([1]);
        await harness.ExecuteAsync();

        Assert.Equal(IntakeOcrState.Completed, (await harness.ReadAsync()).State);
        Assert.Equal(2, harness.Provider.Analyses);
        var kept = await harness.ReadFailureCodesAsync();
        Assert.NotNull(kept);
        Assert.Equal(
            [ProcessIntakeOcr.SourceAwaitingCustodyCode, ProcessIntakeOcr.SourceUnreadableCode, "ocr_provider_refused"],
            kept);
        Assert.All(harness.Documents.Requests, request => Assert.True(request.BeforeCustody));
    }

    /// <summary>
    /// An operation recorded before failure codes were kept reads as before and
    /// starts its list at its next failure.
    /// </summary>
    [Fact]
    public async Task AnEnvelopeWrittenBeforeFailureCodesWereKeptStartsItsListAtTheNextFailure()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.WriteEnvelopeWithoutFailureCodesAsync();
        Assert.Null(await harness.ReadFailureCodesAsync());
        harness.Documents.Faults.Enqueue(new IntakeCustodyUnavailableException("pending custody, no retained copy"));

        await harness.ExecuteAsync();

        var operation = await harness.ReadAsync();
        Assert.Equal(IntakeOcrState.RetryScheduled, operation.State);
        Assert.Equal(1, operation.AttemptCount);
        var kept = await harness.ReadFailureCodesAsync();
        Assert.NotNull(kept);
        Assert.Equal([ProcessIntakeOcr.SourceAwaitingCustodyCode], kept);
    }

    /// <summary>
    /// An e-mail whose instruction is a scan makes no Case until OCR has read
    /// it, then makes the one the typed letter would. Later deliveries of the
    /// completion evaluate nothing again and allocate no second reference.
    /// </summary>
    [Fact]
    public async Task AScannedInstructionMakesItsCaseOnceWhenItsOcrCompletes()
    {
        await using var scan = await ScannedMail.CreateAsync();
        var waiting = await scan.ReadReceiptAsync();
        Assert.Equal(IntakeDecision.OcrRequired, waiting.Decision);
        Assert.Null(waiting.CurrentCaseId);
        Assert.Equal(0, await scan.CountReevaluationsAsync());

        await scan.CompleteOcrAsync(ScannedMail.Letter);
        Assert.Equal(1, await scan.CountReevaluationsAsync());
        await scan.DrainAsync();

        var read = await scan.ReadReceiptAsync();
        Assert.Equal(IntakeDecision.CaseCreated, read.Decision);
        Assert.Equal("QDOS", read.InstructionDraft?.SuggestedPrincipalCode);
        Assert.Equal("Scanned Claimant", read.InstructionDraft?.ClaimantName);
        Assert.Equal("AB12CDE", read.InstructionDraft?.VehicleRegistration);
        var caseId = Assert.IsType<Guid>(read.CurrentCaseId);
        Assert.Equal(1, await scan.CountAsync("Cases"));

        await scan.CompleteOcrAsync(ScannedMail.Letter);
        await scan.CompleteOcrAsync(ScannedMail.Letter);
        await scan.DrainAsync();

        var after = await scan.ReadReceiptAsync();
        Assert.Equal(caseId, after.CurrentCaseId);
        Assert.Equal(read.Version, after.Version);
        Assert.Equal(1, scan.Provider.Analyses);
        Assert.Equal(1, await scan.CountReevaluationsAsync());
        Assert.Equal(1, await scan.CountAsync("Cases"));
    }

    [Fact]
    public async Task AScanMatchingNoLetterIsLeftForSortingAndNoLongerRequiresOcr()
    {
        await using var scan = await ScannedMail.CreateAsync();

        await scan.CompleteOcrAsync("Thank you for your call this morning.");
        await scan.DrainAsync();

        var read = await scan.ReadReceiptAsync();
        Assert.Equal(IntakeDecision.NeedsSorting, read.Decision);
        Assert.Null(read.FailureCode);
        Assert.Null(read.FailureReason);
        Assert.Null(read.CurrentCaseId);
        Assert.Equal(0, await scan.CountAsync("Cases"));
    }

    /// <summary>
    /// An intermediary's e-mail waits for its scan. When OCR ends without text,
    /// refused by the provider or given up on by the queue, the e-mail is left
    /// for sorting with the route's reason, once, and nothing begins OCR again.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnIntermediarysScanIsLeftForSortingWhenItsOcrEndsWithoutText(bool poisoned)
    {
        await using var scan = await ScannedMail.CreateAsync(fromIntermediary: true);
        var waiting = await scan.ReadReceiptAsync();
        Assert.Equal(IntakeDecision.OcrRequired, waiting.Decision);
        Assert.Equal(MailRouteDisposition.NoMatch, waiting.MailRouteDecision?.Disposition);
        var work = await scan.CountAsync("ExternalWorkItems");

        if (poisoned)
        {
            await scan.PoisonOcrAsync();
        }
        else
        {
            await scan.RefuseOcrAsync();
        }

        Assert.Equal(1, await scan.CountReevaluationsAsync());
        await scan.DrainAsync();

        var settled = await scan.ReadReceiptAsync();
        Assert.Equal(IntakeDecision.NeedsSorting, settled.Decision);
        Assert.Equal(settled.MailRouteDecision?.Reason, settled.DecisionReason);
        Assert.Null(settled.FailureCode);
        Assert.Null(settled.FailureReason);
        Assert.Null(settled.CurrentCaseId);
        Assert.Equal(0, await scan.CountAsync("Cases"));
        Assert.Equal(work, await scan.CountAsync("ExternalWorkItems"));

        await scan.RefuseOcrAsync();
        Assert.Equal(poisoned ? 0 : 1, scan.Provider.Analyses);
        Assert.Equal(1, await scan.CountReevaluationsAsync());
        Assert.Equal(settled.Version, (await scan.ReadReceiptAsync()).Version);
    }

    /// <summary>
    /// Staff's Retry OCR decides an intermediary's e-mail that an earlier end of
    /// OCR left for sorting, as a first completion would, and does so once. A
    /// Re-evaluate in between settles nothing.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARetryThatReadsAnIntermediarysSettledScanMakesItsCase(bool reevaluatedBetween)
    {
        await using var scan = await ScannedMail.CreateAsync(fromIntermediary: true);
        await scan.RefuseOcrAsync();
        await scan.DrainAsync();
        if (reevaluatedBetween)
        {
            await scan.StaffReevaluateAsync();
            await scan.DrainAsync();
        }

        Assert.Equal(IntakeDecision.NeedsSorting, (await scan.ReadReceiptAsync()).Decision);
        var evaluations = await scan.CountReevaluationsAsync();

        await scan.StaffRetryOcrAsync();
        await scan.CompleteOcrAsync(ScannedMail.Letter);
        Assert.Equal(evaluations + 1, await scan.CountReevaluationsAsync());
        await scan.DrainAsync();

        var read = await scan.ReadReceiptAsync();
        Assert.Equal(IntakeDecision.CaseCreated, read.Decision);
        Assert.Equal(MailRouteKind.Intermediary, read.MailRouteDecision?.SelectedRoute?.Kind);
        Assert.Equal("Scanned Claimant", read.InstructionDraft?.ClaimantName);
        Assert.NotNull(read.CurrentCaseId);
        Assert.Equal(1, await scan.CountAsync("Cases"));

        await scan.CompleteOcrAsync(ScannedMail.Letter);
        Assert.Equal(evaluations + 1, await scan.CountReevaluationsAsync());
        Assert.Equal(2, scan.Provider.Analyses);
    }

    /// <summary>What staff did to the e-mail after it was left for sorting stands when a Retry OCR reads its scan.</summary>
    [Theory]
    [InlineData(StaffChange.Corrected)]
    [InlineData(StaffChange.LinkedAndUnlinked)]
    [InlineData(StaffChange.Dismissed)]
    public async Task ARetryLeavesAnIntermediarysEmailStaffSettledAlone(StaffChange change)
    {
        await using var scan = await ScannedMail.CreateAsync(fromIntermediary: true);
        await scan.RefuseOcrAsync();
        await scan.DrainAsync();
        await scan.ApplyAsync(change);
        var evaluations = await scan.CountReevaluationsAsync();

        await scan.StaffRetryOcrAsync();
        var settled = await scan.ReadReceiptAsync();
        await scan.CompleteOcrAsync(ScannedMail.Letter);

        Assert.Equal(2, scan.Provider.Analyses);
        Assert.Equal(evaluations, await scan.CountReevaluationsAsync());
        var after = await scan.ReadReceiptAsync();
        Assert.Equal(settled.Version, after.Version);
        Assert.Equal(settled.Decision, after.Decision);
        Assert.Equal(settled.InstructionDraft, after.InstructionDraft);
        Assert.Null(after.CurrentCaseId);
    }

    /// <summary>
    /// An e-mail with two scanned documents waits until OCR has read both, then
    /// makes the one Case its letter calls for, whoever sent it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TwoScannedDocumentsMakeTheLettersCaseOnceBothAreRead(bool fromIntermediary)
    {
        await using var scan = await ScannedMail.CreateAsync(fromIntermediary, withSecondScan: true);
        Assert.Equal(IntakeDecision.OcrRequired, (await scan.ReadReceiptAsync()).Decision);

        await scan.CompleteOcrAsync(ScannedMail.Letter);
        await scan.DrainAsync();
        var half = await scan.ReadReceiptAsync();
        Assert.Equal(IntakeDecision.OcrRequired, half.Decision);
        Assert.Equal("ocr_required", half.FailureCode);
        Assert.Equal(0, await scan.CountAsync("Cases"));

        await scan.CompleteOcrAsync(ScannedMail.OrdinaryPage, second: true);
        await scan.DrainAsync();

        var read = await scan.ReadReceiptAsync();
        Assert.Equal(IntakeDecision.CaseCreated, read.Decision);
        Assert.Equal("Scanned Claimant", read.InstructionDraft?.ClaimantName);
        Assert.NotNull(read.CurrentCaseId);
        Assert.Equal(1, await scan.CountAsync("Cases"));
        Assert.Equal(2, await scan.CountReevaluationsAsync());
        Assert.Equal(2, scan.Provider.Analyses);
    }

    /// <summary>A letter OCR read is not held up by the scan beside it once that one's OCR has ended.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AScannedLetterMakesItsCaseWhenTheOtherScansOcrEndsWithoutText(bool fromIntermediary)
    {
        await using var scan = await ScannedMail.CreateAsync(fromIntermediary, withSecondScan: true);
        await scan.CompleteOcrAsync(ScannedMail.Letter);
        await scan.DrainAsync();
        Assert.Equal(IntakeDecision.OcrRequired, (await scan.ReadReceiptAsync()).Decision);

        await scan.RefuseOcrAsync(second: true);
        await scan.DrainAsync();

        var read = await scan.ReadReceiptAsync();
        Assert.Equal(IntakeDecision.CaseCreated, read.Decision);
        Assert.NotNull(read.CurrentCaseId);
        Assert.Equal(1, await scan.CountAsync("Cases"));
    }

    /// <summary>
    /// Retry OCR runs the scan that failed, though another was read after it,
    /// and an intermediary's e-mail left for sorting is then decided.
    /// </summary>
    [Fact]
    public async Task ARetryRunsTheScanThatFailedAndDecidesTheEmail()
    {
        await using var scan = await ScannedMail.CreateAsync(fromIntermediary: true, withSecondScan: true);
        await scan.RefuseOcrAsync();
        await scan.DrainAsync();
        Assert.Equal(IntakeDecision.OcrRequired, (await scan.ReadReceiptAsync()).Decision);
        await scan.CompleteOcrAsync(ScannedMail.OrdinaryPage, second: true);
        await scan.DrainAsync();
        var settled = await scan.ReadReceiptAsync();
        Assert.Equal(IntakeDecision.NeedsSorting, settled.Decision);
        Assert.Equal(settled.MailRouteDecision?.Reason, settled.DecisionReason);

        await scan.StaffRetryOcrAsync();
        await scan.CompleteOcrAsync(ScannedMail.Letter);
        await scan.DrainAsync();

        var read = await scan.ReadReceiptAsync();
        Assert.Equal(IntakeDecision.CaseCreated, read.Decision);
        Assert.Equal(MailRouteKind.Intermediary, read.MailRouteDecision?.SelectedRoute?.Kind);
        Assert.Equal(1, await scan.CountAsync("Cases"));
        Assert.Equal(3, scan.Provider.Analyses);
    }

    /// <summary>What staff corrected after the first scan was read stands, however the second one's OCR ends.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhatStaffCorrectedAfterOneScanWasReadStandsWhenTheOtherEnds(bool withText)
    {
        await using var scan = await ScannedMail.CreateAsync(withSecondScan: true);
        await scan.CompleteOcrAsync(ScannedMail.Letter);
        await scan.DrainAsync();
        await scan.ApplyAsync(StaffChange.Corrected);
        var corrected = await scan.ReadReceiptAsync();
        Assert.Equal("Staff Claimant", corrected.InstructionDraft?.ClaimantName);

        if (withText)
        {
            await scan.CompleteOcrAsync(ScannedMail.OrdinaryPage, second: true);
        }
        else
        {
            await scan.RefuseOcrAsync(second: true);
        }

        await scan.DrainAsync();

        var after = await scan.ReadReceiptAsync();
        Assert.Equal(corrected.Decision, after.Decision);
        Assert.Equal(corrected.InstructionDraft, after.InstructionDraft);
        Assert.Null(after.CurrentCaseId);
        Assert.Equal(0, await scan.CountAsync("Cases"));
    }

    /// <summary>
    /// A receipt whose OCR had already been applied while it stayed waiting is
    /// left as it is, until staff press Re-evaluate: that reads the kept OCR
    /// text and asks the provider for nothing.
    /// </summary>
    [Fact]
    public async Task AReceiptAlreadyWaitingIsUntouchedUntilStaffReevaluateItFromTheKeptOcrText()
    {
        await using var scan = await ScannedMail.CreateAsync();
        await scan.RecordAppliedOcrAsync(ScannedMail.Letter);
        var waiting = await scan.ReadReceiptAsync();

        await scan.CompleteOcrAsync(ScannedMail.Letter);
        Assert.Equal(0, await scan.CountReevaluationsAsync());
        Assert.Equal(waiting.Version, (await scan.ReadReceiptAsync()).Version);

        await scan.StaffReevaluateAsync();
        await scan.DrainAsync();

        var read = await scan.ReadReceiptAsync();
        Assert.Equal(IntakeDecision.CaseCreated, read.Decision);
        Assert.NotNull(read.CurrentCaseId);
        Assert.Equal(1, await scan.CountAsync("Cases"));
        Assert.Equal(0, scan.Provider.Analyses);
    }

    /// <summary>
    /// What staff did to the e-mail after OCR completed and before the Worker
    /// evaluated it stands: the evaluation changes nothing, no Case follows
    /// from it, and its work is finished rather than retried.
    /// </summary>
    [Theory]
    [InlineData(StaffChange.Corrected)]
    [InlineData(StaffChange.Linked)]
    [InlineData(StaffChange.LinkedAndUnlinked)]
    [InlineData(StaffChange.Dismissed)]
    public async Task AnEmailStaffSettledAfterItsOcrCompletedIsNotEvaluated(StaffChange change)
    {
        await using var scan = await ScannedMail.CreateAsync();
        await scan.CompleteOcrAsync(ScannedMail.Letter);
        Assert.Equal(1, await scan.CountReevaluationsAsync());
        await scan.ApplyAsync(change);
        var settled = await scan.ReadReceiptAsync();
        var cases = await scan.CountAsync("Cases");
        var evaluations = await scan.CountAsync("IntakeEvaluations");

        await scan.DrainAsync();

        var after = await scan.ReadReceiptAsync();
        Assert.Equal(settled.Version, after.Version);
        Assert.Equal(settled.Decision, after.Decision);
        Assert.Equal(settled.InstructionDraft, after.InstructionDraft);
        Assert.Equal(settled.CurrentCaseId, after.CurrentCaseId);
        Assert.Equal(cases, await scan.CountAsync("Cases"));
        Assert.Equal(evaluations, await scan.CountAsync("IntakeEvaluations"));
        Assert.Equal(0, await scan.CountAsync("Triage"));
        // It no longer says an evaluation is coming.
        Assert.Equal(after.Decision == IntakeDecision.OcrRequired ? "ocr_required" : null, after.FailureCode);

        // Staff's own Re-evaluate is theirs, and reads the scan.
        if (change is StaffChange.Dismissed)
        {
            await scan.StaffReevaluateAsync();
            await scan.DrainAsync();
            Assert.Equal("Scanned Claimant", (await scan.ReadReceiptAsync()).InstructionDraft?.ClaimantName);
        }
    }

    /// <summary>
    /// A first pass that stopped once it had stored the receipt still owes its
    /// evaluation record and the holding of its files. The work that finishes
    /// for a receipt staff have settled since does both, and a redelivery of it
    /// reads as completed work.
    /// </summary>
    [Fact]
    public async Task AnUnfinishedFirstPassIsFinishedWhenStaffSettledItsEmail()
    {
        await using var scan = await ScannedMail.CreateAsync();
        var held = CustodyOf(await scan.ReadReceiptAsync());
        Assert.Contains(held, asset => asset.State == IncomingArtifactCustodyState.Confirmed);
        await scan.CompleteOcrAsync(ScannedMail.Letter);
        await scan.UndoFirstPassAfterItsReceiptAsync();
        await scan.ApplyAsync(StaffChange.Dismissed);
        Assert.DoesNotContain(
            CustodyOf(await scan.ReadReceiptAsync()),
            asset => asset.State == IncomingArtifactCustodyState.Confirmed);

        await scan.DrainAsync();
        await scan.ReplayAsync();

        var after = await scan.ReadReceiptAsync();
        Assert.Equal(IntakeDecision.OcrRequired, after.Decision);
        Assert.Equal(held, CustodyOf(after));
        Assert.Equal(1, await scan.CountAsync("IntakeEvaluations"));
        Assert.Equal(0, await scan.CountAsync("Cases"));

        static (Guid Id, IncomingArtifactCustodyState State)[] CustodyOf(IntakeReceipt receipt) =>
            [.. receipt.AssetRecords.Select(asset => (asset.Id, asset.CustodyState)).OrderBy(asset => asset.Id)];
    }

    /// <summary>
    /// The retry of a hand-over that failed after the evaluation was refused is
    /// that evaluation again: it holds the files, and never joins the Case the
    /// e-mail matches.
    /// </summary>
    [Theory]
    [InlineData(StaffChange.Dismissed)]
    [InlineData(StaffChange.LinkedAndUnlinked)]
    public async Task ARetriedHandOverNeverJoinsACaseForAnEmailStaffSettled(StaffChange change)
    {
        await using var scan = await ScannedMail.CreateAsync();
        await scan.CompleteOcrAsync(ScannedMail.Letter);
        await scan.UndoFirstPassAfterItsReceiptAsync();
        await scan.MatchToAnotherCaseAsync();
        await scan.ApplyAsync(change);
        var cases = await scan.CountAsync("Cases");

        await scan.RunWithAFailedHandOverAsync();

        var after = await scan.ReadReceiptAsync();
        Assert.Null(after.CurrentCaseId);
        Assert.Equal(IntakeDecision.OcrRequired, after.Decision);
        Assert.Equal("ocr_required", after.FailureCode);
        Assert.Contains(after.AssetRecords, asset => asset.CustodyState == IncomingArtifactCustodyState.Confirmed);
        Assert.Equal(cases, await scan.CountAsync("Cases"));
        Assert.Equal(1, await scan.CountAsync("IntakeEvaluations"));
    }

    /// <summary>
    /// An evaluation queued by a completed scan starts with the full retry
    /// budget, so a transient fault on its first attempt is rescheduled rather
    /// than failing the e-mail as though its attempts were spent on earlier
    /// evaluations.
    /// </summary>
    [Fact]
    public async Task AnEvaluationQueuedByCompletedOcrStartsWithAFreshRetryBudget()
    {
        await using var scan = await ScannedMail.CreateAsync();
        await scan.SetWorkItemAttemptsAsync(ProcessQueuedIntake.RetryDelays.Length);
        await scan.CompleteOcrAsync(ScannedMail.Letter);
        await scan.UndoFirstPassAfterItsReceiptAsync();
        await scan.MatchToAnotherCaseAsync();
        await scan.ApplyAsync(StaffChange.Dismissed);

        var afterFailure = await scan.RunQueuedEvaluationWithFailedHandOverAsync();

        Assert.Equal(IntakeWorkState.RetryScheduled, afterFailure.State);
        Assert.NotEqual(IntakeWorkState.Failed, afterFailure.State);
        Assert.Equal(1, afterFailure.AttemptCount);
    }

    /// <summary>
    /// A category staff corrected while the evaluation was queued does not hold
    /// it back: the scan is read, its Case is made and the category stays theirs.
    /// </summary>
    [Fact]
    public async Task ACategoryCorrectedAfterOcrCompletedIsKeptByTheEvaluation()
    {
        await using var scan = await ScannedMail.CreateAsync();
        await scan.CompleteOcrAsync(ScannedMail.Letter);
        await scan.CorrectCategoryAsync(MailCategory.NewInstruction, CaseType.Inspection);

        await scan.DrainAsync();

        var read = await scan.ReadReceiptAsync();
        Assert.Equal(IntakeDecision.CaseCreated, read.Decision);
        Assert.Equal("Scanned Claimant", read.InstructionDraft?.ClaimantName);
        Assert.NotNull(read.CurrentCaseId);
        Assert.Equal(1, await scan.CountAsync("Cases"));
        Assert.True(read.IsMailClassificationCorrected);
        Assert.Equal(CaseType.Inspection, read.MailClassificationDecision?.CaseType);
    }

    /// <summary>
    /// An evaluation interrupted after it replaced the receipt's has moved the
    /// receipt itself: its retry is the same evaluation, not a superseded one.
    /// </summary>
    [Fact]
    public async Task AnInterruptedEvaluationIsFinishedByItsRetry()
    {
        await using var scan = await ScannedMail.CreateAsync();
        await scan.CompleteOcrAsync(ScannedMail.Letter);
        await scan.ReplaceEvaluationOnlyAsync();
        var interrupted = await scan.ReadReceiptAsync();
        Assert.Equal(IntakeDecision.CaseCreated, interrupted.Decision);
        Assert.Null(interrupted.CurrentCaseId);

        await scan.DrainAsync();

        Assert.NotNull((await scan.ReadReceiptAsync()).CurrentCaseId);
        Assert.Equal(1, await scan.CountAsync("Cases"));
    }

    public enum StaffChange
    {
        Corrected,
        Linked,
        LinkedAndUnlinked,
        Dismissed
    }

    /// <summary>
    /// One QDOS e-mail whose attached instruction is a scan, with or without a
    /// second scanned document, taken through the mailbox route to the point
    /// where it waits for OCR.
    /// </summary>
    private sealed class ScannedMail : IAsyncDisposable
    {
        public const string Letter =
            "ENGINEER NOTIFICATION\nQDOS\nOur Client’s Vehicle: Ford Focus\nRegistration: AB12 CDE\n"
            + "Claimant Name: Scanned Claimant\nClaim Number: SCAN-1\nVehicle Make: Ford\nVehicle Model: Focus\n"
            + "Vehicle Mileage: 41200\nDate of Incident: 01/02/2026\nInspection Address: 1 Test Street, London";

        public const string OrdinaryPage = "Thank you for your call this morning.";

        private readonly IntakeWebApplicationFactory factory;
        private readonly Guid receiptId;
        private readonly Guid operationId;
        private readonly Guid? secondOperationId;

        private ScannedMail(
            IntakeWebApplicationFactory factory, Guid receiptId, Guid operationId, Guid? secondOperationId)
        {
            this.factory = factory;
            this.receiptId = receiptId;
            this.operationId = operationId;
            this.secondOperationId = secondOperationId;
        }

        public FakeProvider Provider { get; } = new();

        private const string IntermediaryDomain = "linked-claims.example";

        public static async Task<ScannedMail> CreateAsync(bool fromIntermediary = false, bool withSecondScan = false)
        {
            (string FileName, string MediaType, byte[] Content)[] attachments =
            [
                ("instruction.pdf", "application/pdf", MultiFormatIntakeWebTests.CreateScannedPagePdf()),
                ("second.pdf", "application/pdf", MultiFormatIntakeWebTests.CreateScannedPagePdf(width: 600))
            ];
            var factory = new IntakeWebApplicationFactory();
            if (fromIntermediary)
            {
                await LinkIntermediaryAsync(factory.Services);
            }

            var receiptId = await MailboxIntakeTestData.SubmitAndProcessAsync(
                factory.Services,
                IntakeTestEvidence.CreateEmail(
                    "scanned-instruction.eml",
                    "Please see the attached instruction.",
                    senderAddress: fromIntermediary ? $"handler@{IntermediaryDomain}" : "instructions@qdosassist.co.uk",
                    attachments: withSecondScan ? attachments : attachments[..1]));
            await using var scope = factory.Services.CreateAsyncScope();
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            var operationIds = await context.Set<IntakeOcrOperationEntity>().AsNoTracking()
                .Join(
                    context.Set<IntakeAssetEntity>(),
                    operation => operation.IntakeAssetId,
                    asset => asset.Id,
                    (operation, asset) => new { operation.Id, asset.FileName })
                .OrderBy(item => item.FileName)
                .Select(item => item.Id)
                .ToArrayAsync();
            Assert.Equal(withSecondScan ? 2 : 1, operationIds.Length);
            return new(factory, receiptId, operationIds[0], withSecondScan ? operationIds[1] : null);
        }

        /// <summary>A Claim Source linked to QDOS, whose mail is an intermediary's.</summary>
        private static async Task LinkIntermediaryAsync(IServiceProvider services)
        {
            await using var scope = services.CreateAsyncScope();
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            var qdos = await SeededPrincipals.QdosAsync(context);
            var source = new OrganizationEntity
            {
                Id = Guid.NewGuid(),
                Role = "claim_source",
                Name = "Linked Claims",
                Email = $"desk@{IntermediaryDomain}"
            };
            context.Add(source);
            context.Add(new ContactPrincipalLinkEntity { PrincipalId = qdos.Id, OrganizationId = source.Id });
            await context.SaveChangesAsync();
        }

        /// <summary>Runs the Worker's OCR for one scan; the provider reads this text on it.</summary>
        public Task CompleteOcrAsync(string text, bool second = false) => RunOcrAsync(() => Result(text), second);

        /// <summary>Runs the Worker's OCR for one scan; the provider refuses it for good.</summary>
        public Task RefuseOcrAsync(bool second = false) => RunOcrAsync(
            () => new(
                IntakeOcrState.Failed,
                IntakeOcrProviderIdentity.Provider,
                IntakeOcrProviderIdentity.ModelId,
                IntakeOcrProviderIdentity.ApiVersion,
                Failure: new("ocr_provider_refused", "refused", Retryable: false)),
            second);

        /// <summary>The queue gives up on the scan's OCR before any delivery of it finished.</summary>
        public async Task PoisonOcrAsync()
        {
            await using var scope = this.factory.Services.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var clock = services.GetRequiredService<TimeProvider>();
            await new ReconcilePoisonedExternalWork(
                new EfExternalWorkStore(services.GetRequiredService<IDbContextFactory<PegasusDbContext>>(), clock),
                clock,
                new SettleReceiptAwaitingOcr(
                    Store(services),
                    services.GetRequiredService<IIntakeReceiptQueries>(),
                    services.GetRequiredService<IIntakeMutationStore>(),
                    clock)).ExecuteAsync(this.operationId);
        }

        private async Task RunOcrAsync(Func<IntakeOcrResult> analyze, bool second)
        {
            Provider.OnAnalyze = analyze;
            await using var scope = this.factory.Services.CreateAsyncScope();
            var services = scope.ServiceProvider;
            await new ProcessIntakeOcr(
                Store(services),
                Provider,
                services.GetRequiredService<IReadLogicalDocumentVersion>(),
                services.GetRequiredService<IIntakeMutationStore>(),
                services.GetRequiredService<RecordThirdPartyReportReading>(),
                services.GetRequiredService<IIntakeReceiptQueries>(),
                services.GetRequiredService<TimeProvider>()).ExecuteAsync(
                    second ? this.secondOperationId!.Value : this.operationId, CancellationToken.None);
        }

        /// <summary>The operation completed and applied, with the receipt still waiting.</summary>
        public async Task RecordAppliedOcrAsync(string text)
        {
            await using var scope = this.factory.Services.CreateAsyncScope();
            var store = Store(scope.ServiceProvider);
            var pending = Assert.IsType<IntakeOcrOperation>(await store.FindAsync(this.operationId, CancellationToken.None));
            var completed = await store.CompleteAsync(pending.Id, pending.Version, Result(text), CancellationToken.None);
            await store.CompleteAnalysisAsync(completed.Id, completed.Version, CancellationToken.None);
        }

        /// <summary>Staff's Retry OCR of the failed operation; the Worker's next run resumes it.</summary>
        public async Task StaffRetryOcrAsync()
        {
            var receipt = await ReadReceiptAsync();
            await using var scope = this.factory.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IRetryIntakeOcr>().ExecuteAsync(
                new(
                    receipt.Id,
                    receipt.Version,
                    ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]),
                    $"retry-scan:{Guid.NewGuid():N}",
                    "Read the scan again."),
                CancellationToken.None);
        }

        public async Task StaffReevaluateAsync()
        {
            var receipt = await ReadReceiptAsync();
            await using var scope = this.factory.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IReevaluateIntake>().ExecuteAsync(
                new(
                    receipt.Id,
                    receipt.Version,
                    ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]),
                    $"reevaluate-scan:{Guid.NewGuid():N}",
                    "Read the scan."),
                CancellationToken.None);
        }

        public async Task ApplyAsync(StaffChange change)
        {
            var receipt = await ReadReceiptAsync();
            var staff = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
            await using var scope = this.factory.Services.CreateAsyncScope();
            var services = scope.ServiceProvider;
            switch (change)
            {
                case StaffChange.Corrected:
                    await services.GetRequiredService<IIntakeMutationStore>().ResolveAsync(
                        new(
                            receipt.Id, receipt.Version, staff, $"correct-scan:{Guid.NewGuid():N}", "Read off the scan.",
                            IntakeResolutionKind.CorrectDraft,
                            new("QDOS", "Staff Claimant", "STAFF-1", "XY34ZZZ", "Ford", "Focus", null, null, null, null)),
                        services.GetRequiredService<TimeProvider>().GetUtcNow(),
                        CancellationToken.None);
                    break;
                case StaffChange.Linked:
                case StaffChange.LinkedAndUnlinked:
                    var (_, _, caseId) = await QdosAllocationRecoveryTests.FailedBesideACaseAsync(
                        this.factory.Services, "SCANA");
                    await QdosAllocationRecoveryTests.LinkAsync(this.factory.Services, receipt.Id, caseId);
                    if (change is StaffChange.LinkedAndUnlinked)
                    {
                        await UnlinkAsync(services, staff, caseId);
                    }
                    break;
                case StaffChange.Dismissed:
                    Assert.NotNull(await services.GetRequiredService<DismissRetainedMail>().ExecuteAsync(
                        new(await RetainMessageAsync(receipt), staff, Guid.NewGuid().ToString("N")),
                        CancellationToken.None));
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(change));
            }
        }

        public async Task CorrectCategoryAsync(MailCategory category, CaseType caseType)
        {
            var receipt = await ReadReceiptAsync();
            var messageId = await RetainMessageAsync(receipt);
            await using var scope = this.factory.Services.CreateAsyncScope();
            Assert.NotNull(await scope.ServiceProvider.GetRequiredService<CorrectRetainedMailClassification>().ExecuteAsync(
                ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]),
                new(messageId, 1, category, "The attachment is an instruction.", caseType)));
        }

        /// <summary>
        /// The first pass as it stands when it stops between storing the receipt
        /// and recording its evaluation, with OCR's evaluation queued since.
        /// </summary>
        public async Task UndoFirstPassAfterItsReceiptAsync()
        {
            await using var scope = this.factory.Services.CreateAsyncScope();
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            var work = await context.IntakeWorkItems.SingleAsync(item => item.ProcessedReceiptId == this.receiptId);
            Assert.Equal("pending", work.State);
            work.CompletedAtUtc = null;
            context.IntakeEvaluations.Remove(
                await context.IntakeEvaluations.SingleAsync(item => item.ProcessedReceiptId == this.receiptId));
            foreach (var asset in await context.IntakeAssets
                .Where(item => item.IntakeReceiptId == this.receiptId).ToListAsync())
            {
                asset.CustodyStatus = null;
            }

            await context.SaveChangesAsync();
        }

        /// <summary>The e-mail's first reading matched one Case, which nothing has joined it to.</summary>
        public async Task MatchToAnotherCaseAsync()
        {
            var (_, _, caseId) = await QdosAllocationRecoveryTests.FailedBesideACaseAsync(this.factory.Services, "SCANB");
            await using var scope = this.factory.Services.CreateAsyncScope();
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            await context.IntakeCaseMatchDecisions
                .Where(item => item.IntakeReceiptId == this.receiptId).ExecuteDeleteAsync();
            context.IntakeCaseMatchDecisions.Add(new()
            {
                IntakeReceiptId = this.receiptId,
                Outcome = "unique_match",
                MatchedCaseId = caseId,
                MatchKeysJson = EfIntakeReceiptStore.SerializeEnvelope(new CaseMatchKeys("SCAN-1", null, null, null, null)),
                CandidatesJson = EfIntakeReceiptStore.SerializeEnvelope(Array.Empty<CaseMatchCandidateEvaluation>()),
                Reason = "One Case holds the reference.",
                PolicyKey = PrincipalCaseMatchPolicy.Key,
                PolicyVersion = PrincipalCaseMatchPolicy.Version
            });
            await context.SaveChangesAsync();
        }

        /// <summary>Puts the e-mail's work item at the given attempt count.</summary>
        public async Task SetWorkItemAttemptsAsync(int attempts)
        {
            await using var scope = this.factory.Services.CreateAsyncScope();
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            var work = await context.IntakeWorkItems.SingleAsync(item => item.ProcessedReceiptId == this.receiptId);
            work.AttemptCount = attempts;
            await context.SaveChangesAsync(CancellationToken.None);
        }

        /// <summary>Runs the queued evaluation once with its first hand-over to holding failing; returns its work item.</summary>
        public async Task<IntakeWorkItem> RunQueuedEvaluationWithFailedHandOverAsync()
        {
            await using var scope = this.factory.Services.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var workStore = services.GetRequiredService<IIntakeWorkStore>();
            var stagedReceiptId = await StagedReceiptIdAsync(services);
            var custody = new FirstHandOverFails(services.GetRequiredService<ICaseArtifactCustody>());
            var retention = new RetainIncomingArtifact(
                custody, services.GetRequiredService<IIncomingArtifactRetentionStore>());
            var processor = ActivatorUtilities.CreateInstance<ProcessQueuedIntake>(
                services, ActivatorUtilities.CreateInstance<ProcessIntake>(services, retention));
            var now = services.GetRequiredService<TimeProvider>().GetUtcNow();

            var dispatch = Assert.IsType<IntakeWorkItem>(await workStore.ClaimDispatchAsync(
                stagedReceiptId, now, TimeSpan.FromMinutes(1), CancellationToken.None));
            await workStore.MarkDispatchedAsync(dispatch.Id, dispatch.LeaseToken!, now, CancellationToken.None);
            Assert.Equal(QueuedIntakeProcessingOutcome.RetryScheduled, await processor.ExecuteAsync(stagedReceiptId));
            return Assert.IsType<IntakeWorkItem>(await IntakeWorkItemReads.FindAsync(services, stagedReceiptId));
        }

        /// <summary>Runs the queued evaluation with its first hand-over to holding failing, then its retry.</summary>
        public async Task RunWithAFailedHandOverAsync()
        {
            await using var scope = this.factory.Services.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var workStore = services.GetRequiredService<IIntakeWorkStore>();
            var stagedReceiptId = await StagedReceiptIdAsync(services);
            var custody = new FirstHandOverFails(services.GetRequiredService<ICaseArtifactCustody>());
            var retention = new RetainIncomingArtifact(
                custody, services.GetRequiredService<IIncomingArtifactRetentionStore>());
            var processor = ActivatorUtilities.CreateInstance<ProcessQueuedIntake>(
                services, ActivatorUtilities.CreateInstance<ProcessIntake>(services, retention));
            var now = services.GetRequiredService<TimeProvider>().GetUtcNow();

            Assert.Equal(QueuedIntakeProcessingOutcome.RetryScheduled, await RunAsync(now));
            Assert.Equal(QueuedIntakeProcessingOutcome.NoOp, await RunAsync(now.AddHours(1)));
            Assert.NotNull(await workStore.GetCompletedEvaluationAsync(stagedReceiptId, CancellationToken.None));

            async Task<QueuedIntakeProcessingOutcome> RunAsync(DateTimeOffset at)
            {
                var dispatch = Assert.IsType<IntakeWorkItem>(await workStore.ClaimDispatchAsync(
                    stagedReceiptId, at, TimeSpan.FromMinutes(1), CancellationToken.None));
                await workStore.MarkDispatchedAsync(dispatch.Id, dispatch.LeaseToken!, at, CancellationToken.None);
                return await processor.ExecuteAsync(stagedReceiptId);
            }
        }

        /// <summary>A second delivery of the receipt's completed work.</summary>
        public async Task ReplayAsync()
        {
            await using var scope = this.factory.Services.CreateAsyncScope();
            await IntakeWebDriver.ReplayCompletedWorkAsync(scope.ServiceProvider, this.receiptId);
        }

        private async Task<Guid> RetainMessageAsync(IntakeReceipt receipt)
        {
            await AllocationTestData.SeedRetainedMessageForReceiptAsync(this.factory.Services, receipt);
            await using var scope = this.factory.Services.CreateAsyncScope();
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            return await context.RetainedMailboxMessages
                .Where(item => item.ExternalReceiptToken == receipt.SourceIdentity.ExternalReceiptToken)
                .Select(item => item.Id)
                .SingleAsync();
        }

        private async Task UnlinkAsync(IServiceProvider services, ActionActor staff, Guid caseId)
        {
            await using var context = await services
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            var caseVersion = await context.Cases.AsNoTracking()
                .Where(item => item.Id == caseId)
                .Select(item => item.Version)
                .SingleAsync();
            var lease = await services.GetRequiredService<CaseEditLeases>().ClaimAsync(
                new(caseId, caseVersion, staff, $"unlink-lease:{Guid.NewGuid():N}"), CancellationToken.None);
            var linked = await ReadReceiptAsync();
            Assert.Equal(caseId, linked.CurrentCaseId);
            await services.GetRequiredService<IReverseIntakeLink>().ExecuteAsync(
                new(
                    linked.Id, caseId, linked.Version, lease.Version, lease.Token, staff,
                    $"unlink-scan:{Guid.NewGuid():N}", "Not this Case."),
                CancellationToken.None);
        }

        /// <summary>The queued evaluation up to its replacement of the receipt's, and no step after it.</summary>
        public async Task ReplaceEvaluationOnlyAsync()
        {
            var receipt = await ReadReceiptAsync();
            var source = Assert.IsType<IntakeAssetRecord>(IntakeFileIdentity.SourceAsset(receipt));
            await using var scope = this.factory.Services.CreateAsyncScope();
            var content = Assert.IsType<ReadOnlyMemory<byte>>(await scope.ServiceProvider
                .GetRequiredService<IIntakeArtifactStore>()
                .ReadAsync(source.StorageKey, CancellationToken.None));
            await scope.ServiceProvider.GetRequiredService<ProcessIntake>().ExecuteRetainedAsync(
                new(
                    receipt.SourceFileName, receipt.MediaType, content, receipt.ReceivedAtUtc,
                    "system-worker:approved-inbox-poller", receipt.SourceIdentity),
                source.StorageKey,
                replaceExisting: true);
        }

        /// <summary>Runs whatever evaluation of the receipt is queued.</summary>
        public async Task DrainAsync()
        {
            await using var scope = this.factory.Services.CreateAsyncScope();
            await IntakeWebDriver.DrainStagedToTerminalAsync(
                scope.ServiceProvider, await StagedReceiptIdAsync(scope.ServiceProvider));
        }

        /// <summary>
        /// The staged receipt the receipt's work item names, as the dispatcher
        /// finds it: an unfinished first pass has no evaluation to find it by.
        /// </summary>
        private async Task<Guid> StagedReceiptIdAsync(IServiceProvider services)
        {
            await using var context = await services
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            return await context.IntakeWorkItems.AsNoTracking()
                .Where(item => item.ProcessedReceiptId == this.receiptId)
                .Select(item => item.StagedReceiptId)
                .SingleAsync();
        }

        public async Task<IntakeReceipt> ReadReceiptAsync()
        {
            await using var scope = this.factory.Services.CreateAsyncScope();
            return Assert.IsType<IntakeReceipt>(await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(this.receiptId, CancellationToken.None));
        }

        public async Task<int> CountReevaluationsAsync()
        {
            await using var scope = this.factory.Services.CreateAsyncScope();
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            return await context.IntakeMutationHistory.AsNoTracking().CountAsync(
                item => item.IntakeReceiptId == this.receiptId && item.EventType == "intake_reevaluation_queued");
        }

        public Task<int> CountAsync(string table) => AllocationTestData.CountAsync(this.factory.Services, table);

        public async ValueTask DisposeAsync() => await this.factory.DisposeAsync();

        private static EfIntakeOcrOperationStore Store(IServiceProvider services) =>
            new(services.GetRequiredService<IDbContextFactory<PegasusDbContext>>());

        private static IntakeOcrResult Result(string text) => new(
            IntakeOcrState.Completed,
            IntakeOcrProviderIdentity.Provider,
            IntakeOcrProviderIdentity.ModelId,
            IntakeOcrProviderIdentity.ApiVersion,
            "provider-op-1",
            "response-hash-1",
            [
                new(
                    1,
                    text,
                    [.. text.Split('\n').Select(line => new IntakeOcrLine(
                        line,
                        null,
                        [.. line.Split(' ').Select(word => new IntakeOcrWord(word, 0.99, null))]))],
                    [])
            ]);
    }

    private sealed class FirstHandOverFails(ICaseArtifactCustody inner) : ICaseArtifactCustody
    {
        private int calls;

        public Task<CaseArtifactCustodyResult> RetainAsync(
            CaseArtifactCustodyRequest request,
            CancellationToken cancellationToken) =>
            Interlocked.Increment(ref calls) == 1
                ? Task.FromException<CaseArtifactCustodyResult>(new HttpRequestException("Synthetic Box 503."))
                : inner.RetainAsync(request, cancellationToken);
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly IntakeWebApplicationFactory factory;
        private readonly IServiceScope scope;

        private Harness(
            IntakeWebApplicationFactory factory,
            IServiceScope scope,
            Guid workItemId,
            IntakeOcrRequest request)
        {
            this.factory = factory;
            this.scope = scope;
            var services = scope.ServiceProvider;
            ContextFactory = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            Store = new EfIntakeOcrOperationStore(ContextFactory);
            WorkItemId = workItemId;
            Request = request;
            Documents = new SourceFaults(services.GetRequiredService<IReadLogicalDocumentVersion>());
            Command = new ProcessIntakeOcr(
                Store,
                Provider,
                Documents,
                services.GetRequiredService<IIntakeMutationStore>(),
                services.GetRequiredService<RecordThirdPartyReportReading>(),
                services.GetRequiredService<IIntakeReceiptQueries>(),
                TimeProvider.System);
        }

        public Guid WorkItemId { get; }

        public IntakeOcrRequest Request { get; }

        public IDbContextFactory<PegasusDbContext> ContextFactory { get; }

        public EfIntakeOcrOperationStore Store { get; }

        public FakeProvider Provider { get; } = new();

        public SourceFaults Documents { get; }

        public ProcessIntakeOcr Command { get; }

        public static async Task<Harness> CreateAsync()
        {
            var factory = new IntakeWebApplicationFactory();
            var receiptId = await RetainAsync(factory);
            var scope = factory.Services.CreateScope();
            var receipt = await scope.ServiceProvider
                .GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(receiptId, CancellationToken.None)
                ?? throw new InvalidOperationException("The fixture receipt was not retained.");
            var asset = IntakeFileIdentity.SourceAsset(receipt)
                ?? throw new InvalidOperationException("The fixture receipt retained no source asset.");
            var harness = new Harness(
                factory,
                scope,
                Guid.NewGuid(),
                new(receipt.Id, asset.Id, asset.ContentHash, asset.ContentLength,
                    [1], $"ocr:{receipt.Id:N}:1"));
            await harness.Store.BeginAsync(harness.WorkItemId, harness.Request, CancellationToken.None);
            return harness;
        }

        public Task ExecuteAsync() => Command.ExecuteAsync(WorkItemId, CancellationToken.None);

        public async Task ExecuteAfterRestartAsync()
        {
            using var restartedScope = factory.Services.CreateScope();
            var services = restartedScope.ServiceProvider;
            var command = new ProcessIntakeOcr(
                new EfIntakeOcrOperationStore(services.GetRequiredService<IDbContextFactory<PegasusDbContext>>()),
                Provider,
                services.GetRequiredService<IReadLogicalDocumentVersion>(),
                services.GetRequiredService<IIntakeMutationStore>(),
                services.GetRequiredService<RecordThirdPartyReportReading>(),
                services.GetRequiredService<IIntakeReceiptQueries>(),
                services.GetRequiredService<TimeProvider>());
            await command.ExecuteAsync(WorkItemId, default);
        }

        public async Task<IntakeOcrOperation> ReadAsync() =>
            await Store.FindAsync(WorkItemId, CancellationToken.None)
            ?? throw new InvalidOperationException("The operation was not recorded.");

        public async Task<ExternalWorkItemEntity?> ReadWorkItemAsync()
        {
            await using var context = await ContextFactory.CreateDbContextAsync(CancellationToken.None);
            return await context.Set<ExternalWorkItemEntity>().AsNoTracking()
                .SingleOrDefaultAsync(item => item.Id == WorkItemId, CancellationToken.None);
        }

        public Task<RetainedInstructionAnalysis?> ReadReportReadingAsync() =>
            this.scope.ServiceProvider.GetRequiredService<IRetainedInstructionAnalysisStore>()
                .FindByOperationKeyAsync(
                    $"{ThirdPartyReportAnalysis.PolicyKey}:{Request.IntakeAssetId}:ocr:{WorkItemId:N}",
                    CancellationToken.None);

        /// <summary>The failure codes the operation's request envelope keeps, oldest first; null when it keeps none.</summary>
        public async Task<string[]?> ReadFailureCodesAsync()
        {
            await using var context = await ContextFactory.CreateDbContextAsync(CancellationToken.None);
            var json = await context.Set<IntakeOcrOperationEntity>().AsNoTracking()
                .Where(item => item.Id == WorkItemId)
                .Select(item => item.QualifiedPagesJson)
                .SingleAsync(CancellationToken.None);
            using var envelope = JsonDocument.Parse(json);
            return envelope.RootElement.TryGetProperty("failureCodes", out var codes)
                && codes.ValueKind == JsonValueKind.Array
                    ? [.. codes.EnumerateArray().Select(code => code.GetString()!)]
                    : null;
        }

        /// <summary>Rewrites the envelope as one written before failure codes were kept.</summary>
        public async Task WriteEnvelopeWithoutFailureCodesAsync()
        {
            await using var context = await ContextFactory.CreateDbContextAsync(CancellationToken.None);
            var entity = await context.Set<IntakeOcrOperationEntity>()
                .SingleAsync(item => item.Id == WorkItemId, CancellationToken.None);
            var envelope = JsonNode.Parse(entity.QualifiedPagesJson)!.AsObject();
            envelope.Remove("failureCodes");
            entity.QualifiedPagesJson = envelope.ToJsonString();
            await context.SaveChangesAsync(CancellationToken.None);
        }

        /// <summary>Web's half of a person's Retry OCR: the work item is due again with a fresh count.</summary>
        public async Task RequeueForStaffRetryAsync()
        {
            await using var context = await ContextFactory.CreateDbContextAsync(CancellationToken.None);
            var workItem = await context.Set<ExternalWorkItemEntity>()
                .SingleAsync(item => item.Id == WorkItemId, CancellationToken.None);
            EfIntakeOcrOperationStore.RequeueForStaffRetry(workItem, DateTimeOffset.UtcNow);
            await context.SaveChangesAsync(CancellationToken.None);
        }

        public async Task<int> CountOperationsAsync()
        {
            await using var context = await ContextFactory.CreateDbContextAsync(CancellationToken.None);
            return await context.Database
                .SqlQuery<int>($"SELECT COUNT(*) AS Value FROM dbo.IntakeOcrOperations")
                .SingleAsync(CancellationToken.None);
        }

        public async Task<int> CountReevaluationsAsync()
        {
            await using var context = await ContextFactory.CreateDbContextAsync(CancellationToken.None);
            return await context.IntakeMutationHistory.AsNoTracking()
                .CountAsync(
                    item => item.IntakeReceiptId == Request.IntakeReceiptId
                        && item.EventType == "intake_reevaluation_queued",
                    CancellationToken.None);
        }

        public static IntakeOcrResult Completed(IReadOnlyList<int> pages) => new(
            IntakeOcrState.Completed,
            IntakeOcrProviderIdentity.Provider,
            IntakeOcrProviderIdentity.ModelId,
            IntakeOcrProviderIdentity.ApiVersion,
            "provider-op-1",
            "response-hash-1",
            [.. pages.Select(page => new IntakeOcrPage(
                page,
                SyntheticReportPage,
                [new(SyntheticReportPage, new(1, 2, 5, 6, "inch"), [])],
                []))]);

        public async ValueTask DisposeAsync()
        {
            this.scope.Dispose();
            await this.factory.DisposeAsync();
        }

        private static async Task<Guid> RetainAsync(IntakeWebApplicationFactory factory)
        {
            using var client = IntakeWebDriver.CreateClient(factory);
            var email = IntakeTestEvidence.CreateEmail(
                "scan-like-instruction.eml",
                ScanLikeBody,
                senderAddress: "post@an-unrecognised-broker.example",
                subject: "Instruction paperwork");
            var upload = await IntakeWebDriver.UploadAndProcessAsync(
                factory,
                client,
                email.FileName,
                email.MediaType,
                email.Content,
                Guid.NewGuid().ToString("N"));
            return IntakeWebDriver.ReceiptId(upload);
        }
    }

    private sealed class FakeProvider : IIntakeOcrProvider
    {
        public Func<IntakeOcrResult>? OnAnalyze { get; set; }

        public Func<IntakeOcrResult>? OnReconcile { get; set; }

        public int Analyses { get; private set; }

        public int Reconciliations { get; private set; }

        public IntakeOcrRequest? SubmittedRequest { get; private set; }

        public string? SubmittedContentHash { get; private set; }

        public long SubmittedContentLength { get; private set; }

        public async Task<IntakeOcrResult> AnalyzeAsync(
            IntakeOcrRequest request,
            Stream content,
            Func<string, Task> onAccepted,
            CancellationToken cancellationToken)
        {
            IntakeOcrRequest.Validate(request);
            Analyses++;
            SubmittedRequest = request;
            using var received = new MemoryStream();
            await content.CopyToAsync(received, cancellationToken);
            SubmittedContentHash = Convert.ToHexStringLower(SHA256.HashData(received.ToArray()));
            SubmittedContentLength = received.Length;
            var result = OnAnalyze?.Invoke()
                ?? throw new InvalidOperationException("No submission was expected.");
            return await AcceptedAsync(result, onAccepted);
        }

        private static async Task<IntakeOcrResult> AcceptedAsync(
            IntakeOcrResult result, Func<string, Task> onAccepted)
        {
            if (result.ProviderOperationId is { } providerOperationId)
            {
                await onAccepted(providerOperationId);
            }
            return result;
        }

        public Task<IntakeOcrResult> ReconcileAsync(
            IntakeOcrRequest request,
            string providerOperationId,
            CancellationToken cancellationToken)
        {
            Reconciliations++;
            return Task.FromResult(OnReconcile?.Invoke()
                ?? throw new InvalidOperationException("No reconciliation was expected."));
        }
    }

    /// <summary>
    /// The composed logical reader, with the next opens refused as queued; it
    /// keeps every request so a test can see what the command asked for.
    /// </summary>
    private sealed class SourceFaults(IReadLogicalDocumentVersion inner) : IReadLogicalDocumentVersion
    {
        public Queue<Exception> Faults { get; } = new();

        public List<ReadLogicalDocumentVersionRequest> Requests { get; } = [];

        public Task<LogicalDocumentContent> OpenAsync(
            ReadLogicalDocumentVersionRequest request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Faults.TryDequeue(out var fault)
                ? Task.FromException<LogicalDocumentContent>(fault)
                : inner.OpenAsync(request, cancellationToken);
        }
    }
}
