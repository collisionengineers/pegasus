using Pegasus.Core.Assessment;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.ThirdPartyReports;

namespace Pegasus.Core.Tests.Intake;

/// <summary>
/// The OCR operation state machine and its recovery rules. No provider is
/// reached: the fake here is structural, and nothing in it stands in for a real
/// reading of a real document.
/// </summary>
[Collection(ParserRegexBudgetSerialTests.Name)]
public sealed class IntakeOcrTests
{
    private static readonly DateTimeOffset Now = new(2026, 4, 1, 10, 0, 0, TimeSpan.Zero);
    private static readonly byte[] SourceBytes = [1, 2, 3, 4, 5, 6, 7, 8];
    private const string SourceHash = "aa112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";
    private const string ResponseHash = "bb112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";

    /// <summary>OCR text that carries a report signature, so the report reader has something to record.</summary>
    private const string ConnexusPage = """
        Engineer Repairable Report
        Reg No: LD71JHJ
        Connexus Vehicle Assessors
        """;

    [Fact]
    public void AnOcrRequestMustIdentifyOneIncomingSource()
    {
        var source = new IntakeOcrRequest(Guid.NewGuid(), Guid.NewGuid(), SourceHash, 8, [1], "incoming");
        IntakeOcrRequest.Validate(source);
        Assert.Throws<ArgumentException>(() => IntakeOcrRequest.Validate(source with { IntakeReceiptId = Guid.Empty }));
        Assert.Throws<ArgumentException>(() => IntakeOcrRequest.Validate(source with { IntakeAssetId = Guid.Empty }));
    }

    [Fact]
    public async Task AnUnstartedOperationIsSubmittedCompletedAndItsReceiptReevaluatedExactlyOnce()
    {
        var harness = new Harness();
        harness.Provider.OnAnalyze = () => Harness.Completed([2, 5]);

        await harness.ExecuteAsync();

        var operation = harness.Store.Single();
        Assert.Equal(IntakeOcrState.Completed, operation.State);
        Assert.Equal("provider-op-1", operation.ProviderOperationId);
        Assert.Equal(ResponseHash, operation.ResponseSha256);
        Assert.Equal([2, 5], operation.PageResults.Select(page => page.Number));
        Assert.Equal(1, harness.Provider.Analyses);
        Assert.Equal(0, harness.Provider.Reconciliations);

        // The receipt's evaluation is queued after the completion is stored,
        // once, under a key derived from the operation alone.
        var request = Assert.Single(harness.Reevaluations.Requests);
        Assert.Equal($"intake-ocr-completed:{harness.WorkItemId:N}", request.OperationKey);
        Assert.Equal(harness.Receipt.Id, request.ReceiptId);
        Assert.Equal(harness.Receipt.Version, request.ExpectedVersion);
        Assert.Equal(ActorKind.Automation, request.Actor.Kind);
    }

    /// <summary>
    /// A receipt that is not waiting for OCR, or whose Case already exists, is
    /// not evaluated again; the scanned document may still be a report, so the
    /// report reader reads it all the same.
    /// </summary>
    [Theory]
    [InlineData(IntakeDecision.CaseCreated, true)]
    [InlineData(IntakeDecision.NeedsSorting, false)]
    [InlineData(IntakeDecision.OcrRequired, true)]
    public async Task ACompletedOperationReadsTheReportAndLeavesASettledReceiptAlone(
        IntakeDecision decision,
        bool hasCase)
    {
        var harness = new Harness(decision: decision, caseId: hasCase ? Guid.NewGuid() : null);
        harness.Provider.OnAnalyze = () => Harness.Completed([2, 5], ConnexusPage);

        await harness.ExecuteAsync();

        Assert.Equal(IntakeOcrState.Completed, harness.Store.Single().State);
        Assert.True(harness.Store.Single().AnalysisCompleted);
        var reading = Assert.Single(harness.Reports.Records);
        Assert.Equal($"third-party-report:{harness.SourceAssetId}:ocr:{harness.WorkItemId:N}", reading.OperationKey);
        Assert.Equal(harness.SourceAssetId, reading.IntakeAssetId);
        Assert.Equal(harness.Receipt.Id, reading.ReceiptId);
        Assert.Equal(RetainedInstructionAnalysisOutcome.Analyzed, reading.Outcome);
        Assert.Contains(reading.Candidates, candidate => candidate.SourceLabel == "uploaded instruction.pdf, page 2");
        Assert.Empty(harness.Reevaluations.Requests);
    }

    /// <summary>An e-mail staff linked and then unlinked waits for OCR with no Case, and is theirs to sort.</summary>
    [Fact]
    public async Task ACompletedOperationLeavesAReceiptStaffUnlinkedAlone()
    {
        var harness = new Harness(manualAssociationVersion: 1);
        harness.Provider.OnAnalyze = () => Harness.Completed([2, 5], ConnexusPage);

        await harness.ExecuteAsync();

        Assert.True(harness.Store.Single().AnalysisCompleted);
        Assert.Single(harness.Reports.Records);
        Assert.Empty(harness.Reevaluations.Requests);
    }

    [Fact]
    public async Task ACompletedOperationRecognisesTheFiledReportOnTheReceiptsCase()
    {
        var harness = new Harness(decision: IntakeDecision.CaseCreated, caseId: Guid.NewGuid());
        harness.Provider.OnAnalyze = () => Harness.Completed([2, 5], ConnexusPage);

        await harness.ExecuteAsync();

        Assert.Equal(IntakeOcrState.Completed, harness.Store.Single().State);
        Assert.True(harness.Store.Single().AnalysisCompleted);
        var recorded = Assert.Single(harness.Recognition.Recorded);
        Assert.Equal(harness.Receipt.CurrentCaseId, recorded.CaseId);
        Assert.Equal(harness.Receipt.Id, recorded.IntakeReceiptId);
        Assert.Single(harness.Reports.Records);
    }

    [Fact]
    public async Task RecognitionBeforeTheDocumentIsFiledSchedulesARetryWithoutResubmitting()
    {
        var harness = new Harness(decision: IntakeDecision.CaseCreated, caseId: Guid.NewGuid());
        harness.Recognition.Filed = false;
        harness.Provider.OnAnalyze = () => Harness.Completed([2, 5], ConnexusPage);

        await harness.ExecuteAsync();

        var operation = harness.Store.Single();
        Assert.Equal(IntakeOcrState.RetryScheduled, operation.State);
        Assert.False(operation.AnalysisCompleted);
        Assert.StartsWith("ocr_recognition_deferred", operation.LastError, StringComparison.Ordinal);
        Assert.NotNull(operation.Result);
        Assert.Equal(1, harness.Provider.Analyses);
        Assert.Empty(harness.Recognition.Recorded);
    }

    [Fact]
    public async Task ADeferredRecognitionCompletesAfterFilingWithOneSubmission()
    {
        var harness = new Harness(decision: IntakeDecision.CaseCreated, caseId: Guid.NewGuid());
        harness.Recognition.Filed = false;
        harness.Provider.OnAnalyze = () => Harness.Completed([2, 5], ConnexusPage);
        await harness.ExecuteAsync();
        Assert.Equal(IntakeOcrState.RetryScheduled, harness.Store.Single().State);

        // The document is filed on the Case; the next run reads the retained
        // output for it and completes without asking the provider again.
        harness.Recognition.Filed = true;
        await harness.ExecuteAsync();

        var operation = harness.Store.Single();
        Assert.Equal(IntakeOcrState.Completed, operation.State);
        Assert.True(operation.AnalysisCompleted);
        Assert.Equal(1, harness.Provider.Analyses);
        Assert.Single(harness.Recognition.Recorded);
    }

    [Fact]
    public async Task TheSourceIsReadWithoutWaitingForBoxCustody()
    {
        var harness = new Harness();
        harness.Provider.OnAnalyze = () => Harness.Completed([2, 5]);

        await harness.ExecuteAsync();

        Assert.NotEmpty(harness.Documents.Requests);
        Assert.All(harness.Documents.Requests, request => Assert.True(request.BeforeCustody));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASourceAwaitingCustodyIsRecordedApartFromAnUnreadableOne(bool awaitingCustody)
    {
        var harness = new Harness();
        harness.Documents.NextFailure = awaitingCustody
            ? new IntakeCustodyUnavailableException("neither in custody nor retained")
            : new InvalidDataException("the retained copy does not match");

        await harness.ExecuteAsync();

        var operation = harness.Store.Single();
        Assert.Equal(IntakeOcrState.RetryScheduled, operation.State);
        Assert.StartsWith(
            awaitingCustody ? ProcessIntakeOcr.SourceAwaitingCustodyCode : ProcessIntakeOcr.SourceUnreadableCode,
            operation.LastError,
            StringComparison.Ordinal);
        Assert.Equal(0, harness.Provider.Analyses);
    }

    [Fact]
    public async Task APrincipalApiReceiptIsEligibleForOcr()
    {
        var harness = new Harness(sourceChannel: IntakeSourceChannel.PrincipalApi);
        harness.Provider.OnAnalyze = () => Harness.Completed([2, 5]);

        await harness.ExecuteAsync();

        Assert.Equal(IntakeOcrState.Completed, harness.Store.Single().State);
        Assert.Equal(1, harness.Provider.Analyses);
    }

    [Fact]
    public async Task AnAutomationReceiptOperationDoesNotReachTheProvider()
    {
        var harness = new Harness(sourceChannel: IntakeSourceChannel.Automation);

        await harness.ExecuteAsync();

        Assert.Equal(IntakeOcrState.Failed, harness.Store.Single().State);
        Assert.StartsWith("ocr_source_ineligible", harness.Store.Single().LastError, StringComparison.Ordinal);
        Assert.Equal(0, harness.Provider.Analyses);
        Assert.Equal(0, harness.Provider.Reconciliations);
        Assert.Empty(harness.Reevaluations.Requests);
    }

    [Fact]
    public async Task AReplayOfATerminalOperationHasNoSecondSideEffect()
    {
        foreach (var terminal in new[] { IntakeOcrState.Completed, IntakeOcrState.Failed })
        {
            var harness = new Harness(terminal);

            await harness.ExecuteAsync();

            Assert.Equal(0, harness.Provider.Analyses);
            Assert.Equal(0, harness.Provider.Reconciliations);
            Assert.Empty(harness.Reevaluations.Requests);
            Assert.Equal(terminal, harness.Store.Single().State);
        }
    }

    /// <summary>
    /// A receipt held only because its route waited for the text is evaluated
    /// again when OCR ends without it. Any other scan keeps waiting for a
    /// person, and a redelivery of the end asks under the same key.
    /// </summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task OcrThatEndsWithoutTextSettlesOnlyAReceiptWhoseRouteWaitedForIt(
        bool uncertain,
        bool routeWaited)
    {
        var harness = new Harness(mailRoute: routeWaited ? NoRoute : null);
        harness.Provider.OnAnalyze = () => uncertain
            ? throw new HttpRequestException("connection reset")
            : Harness.Failure(IntakeOcrState.Failed, new("ocr_provider_refused", "refused", Retryable: false));

        await harness.ExecuteAsync();

        var ended = harness.Store.Single();
        Assert.Equal(uncertain ? IntakeOcrState.Unknown : IntakeOcrState.Failed, ended.State);
        if (!routeWaited)
        {
            Assert.Empty(harness.Reevaluations.Requests);
            return;
        }

        var request = Assert.Single(harness.Reevaluations.Requests);
        Assert.Equal($"intake-ocr-ended:{harness.WorkItemId:N}:{ended.Version}", request.OperationKey);
        Assert.True(IntakeOcrOperations.IsReevaluationKey(request.OperationKey));
        Assert.Equal(harness.Receipt.Id, request.ReceiptId);
        Assert.Equal(harness.Receipt.Version, request.ExpectedVersion);
        Assert.Equal(uncertain ? "ocr_dependency_failure" : "ocr_provider_refused", request.Reason);
    }

    /// <summary>
    /// A scan whose OCR ends without text has the receipt evaluated when OCR
    /// read another of its scans, whose text the evaluation then decides from.
    /// With nothing read, the receipt stays as it is.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OcrThatEndsWithoutTextHasAReceiptEvaluatedWhenAnotherOfItsScansWasRead(bool otherWasRead)
    {
        var harness = new Harness(withSecondScan: true);
        harness.Store.Seed(new(
            Guid.NewGuid(),
            harness.Receipt.Id,
            harness.Receipt.AssetRecords[1].Id,
            harness.Receipt.AssetRecords[1].ContentHash,
            harness.Receipt.AssetRecords[1].ContentLength,
            [1],
            "ocr-2",
            otherWasRead ? IntakeOcrState.Completed : IntakeOcrState.Failed,
            1,
            Result: otherWasRead ? Harness.Completed([1]) : null,
            AnalysisCompleted: otherWasRead));
        harness.Provider.OnAnalyze = () => Harness.Failure(
            IntakeOcrState.Failed,
            new("ocr_provider_refused", "refused", Retryable: false));

        await harness.ExecuteAsync();

        if (otherWasRead)
        {
            Assert.StartsWith(
                $"{IntakeOcrOperations.SettlementKeyPrefix}{harness.WorkItemId:N}:",
                Assert.Single(harness.Reevaluations.Requests).OperationKey,
                StringComparison.Ordinal);
        }
        else
        {
            Assert.Empty(harness.Reevaluations.Requests);
        }
    }

    [Fact]
    public async Task ARetryStillToComeLeavesTheReceiptWaiting()
    {
        var harness = new Harness(mailRoute: NoRoute);
        harness.Provider.OnAnalyze = () => Harness.Failure(
            IntakeOcrState.Failed,
            new("ocr_provider_unavailable", "timed out", Retryable: true));

        await harness.ExecuteAsync();

        Assert.Equal(IntakeOcrState.RetryScheduled, harness.Store.Single().State);
        Assert.Empty(harness.Reevaluations.Requests);
    }

    /// <summary>The first pass may still hold the receipt when OCR ends: the delivery fails, and the next one settles it.</summary>
    [Fact]
    public async Task AReceiptBusyWhenOcrEndsIsSettledByTheNextDelivery()
    {
        var harness = new Harness(mailRoute: NoRoute);
        harness.Provider.OnAnalyze = () => Harness.Failure(
            IntakeOcrState.Failed,
            new("ocr_provider_refused", "refused", Retryable: false));
        harness.Reevaluations.Failures.Enqueue(new IntakeAlreadyEvaluatingException());

        await Assert.ThrowsAsync<IntakeAlreadyEvaluatingException>(harness.ExecuteAsync);
        Assert.Equal(IntakeOcrState.Failed, harness.Store.Single().State);
        await harness.ExecuteAsync();

        Assert.Equal(1, harness.Provider.Analyses);
        Assert.Equal(2, harness.Reevaluations.Requests.Count);
        Assert.Single(harness.Reevaluations.Requests.Select(request => request.OperationKey).Distinct());
    }

    /// <summary>An e-mail staff linked and then unlinked is theirs to sort, however its OCR ends.</summary>
    [Fact]
    public async Task OcrThatEndsWithoutTextLeavesAReceiptStaffUnlinkedAlone()
    {
        var harness = new Harness(manualAssociationVersion: 1, mailRoute: NoRoute);
        harness.Provider.OnAnalyze = () => Harness.Failure(
            IntakeOcrState.Failed,
            new("ocr_provider_refused", "refused", Retryable: false));

        await harness.ExecuteAsync();

        Assert.Equal(IntakeOcrState.Failed, harness.Store.Single().State);
        Assert.Empty(harness.Reevaluations.Requests);
    }

    /// <summary>
    /// OCR that reads a scan after an evaluation OCR queued left the e-mail for sorting
    /// has it evaluated as a first completion would, unless it was settled,
    /// changed, linked or unlinked since.
    /// </summary>
    [Theory]
    [InlineData(true, null, true)]
    [InlineData(false, null, false)]
    [InlineData(true, 1L, false)]
    public async Task OcrThatReadsAScanReleasedForSortingHasItEvaluated(
        bool released,
        long? manualAssociationVersion,
        bool evaluated)
    {
        var harness = new Harness(
            decision: IntakeDecision.NeedsSorting,
            manualAssociationVersion: manualAssociationVersion,
            mailRoute: NoRoute);
        harness.Store.Released = released;
        harness.Provider.OnAnalyze = () => Harness.Completed([2, 5]);

        await harness.ExecuteAsync();

        Assert.True(harness.Store.Single().AnalysisCompleted);
        if (evaluated)
        {
            Assert.Equal(
                IntakeOcrOperations.ReevaluationKey(harness.WorkItemId),
                Assert.Single(harness.Reevaluations.Requests).OperationKey);
        }
        else
        {
            Assert.Empty(harness.Reevaluations.Requests);
        }
    }

    /// <summary>The route decision of a message no route accepts.</summary>
    private static readonly MailRouteEvaluationResult NoRoute = new(
        MailRouteDisposition.NoMatch, null, [], "No route accepts the sender.", "test-route", 1, [], [], null);

    [Fact]
    public async Task ATimeoutSchedulesASafeRetryAndDoesNotResubmitWithinTheAttempt()
    {
        var harness = new Harness();
        harness.Provider.OnAnalyze = () => Harness.Failure(
            IntakeOcrState.Failed,
            new("ocr_provider_unavailable", "timed out", Retryable: true));

        await harness.ExecuteAsync();

        var operation = harness.Store.Single();
        Assert.Equal(IntakeOcrState.RetryScheduled, operation.State);
        Assert.Equal(Now.AddSeconds(30), operation.RetryAtUtc);
        Assert.Equal(1, operation.AttemptCount);
        Assert.Equal(1, harness.Provider.Analyses);
        Assert.Empty(harness.Reevaluations.Requests);
    }

    [Fact]
    public async Task AFailureToQueueTheEvaluationRetriesRetainedOutputWithoutAnotherProviderCall()
    {
        var harness = new Harness();
        harness.Provider.OnAnalyze = () => Harness.Completed([2, 5]);
        harness.Reevaluations.Failures.Enqueue(new TimeoutException("Injected outage."));

        await harness.ExecuteAsync();
        var pending = harness.Store.Single();
        Assert.Equal(IntakeOcrState.RetryScheduled, pending.State);
        Assert.NotNull(pending.Result);
        Assert.False(pending.AnalysisCompleted);
        Assert.Equal(Now.AddSeconds(30), pending.RetryAtUtc);

        await harness.ExecuteAsync();
        Assert.True(harness.Store.Single().AnalysisCompleted);
        Assert.Equal(IntakeOcrState.Completed, harness.Store.Single().State);
        Assert.Equal(1, harness.Provider.Analyses);
        Assert.Equal(0, harness.Provider.Reconciliations);
        Assert.Equal(2, harness.Reevaluations.Requests.Count);
        Assert.Single(harness.Reevaluations.Requests.Select(request => request.OperationKey).Distinct());

        await harness.ExecuteAsync();
        Assert.Equal(2, harness.Reevaluations.Requests.Count);
    }

    /// <summary>The receipt is being evaluated, or changed, at the moment OCR completes: the completion is applied again later.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReceiptBusyWhenOcrCompletesIsAskedAboutAgain(bool alreadyEvaluating)
    {
        var harness = new Harness();
        harness.Provider.OnAnalyze = () => Harness.Completed([2, 5]);
        harness.Reevaluations.Failures.Enqueue(alreadyEvaluating
            ? new IntakeAlreadyEvaluatingException()
            : new IntakeVersionConflictException());

        await harness.ExecuteAsync();
        Assert.Equal(IntakeOcrState.RetryScheduled, harness.Store.Single().State);
        Assert.False(harness.Store.Single().AnalysisCompleted);

        await harness.ExecuteAsync();
        Assert.True(harness.Store.Single().AnalysisCompleted);
        Assert.Equal(1, harness.Provider.Analyses);
    }

    /// <summary>The evaluation was already queued by an earlier delivery, or staff settled the receipt: nothing is left to do.</summary>
    [Theory]
    [InlineData("queued")]
    [InlineData("case")]
    [InlineData("closed")]
    public async Task AReceiptSettledBeforeTheEvaluationIsQueuedCompletesTheOperation(string settledAs)
    {
        var harness = new Harness();
        harness.Provider.OnAnalyze = () => Harness.Completed([2, 5]);
        harness.Reevaluations.Failures.Enqueue(settledAs switch
        {
            "queued" => new IntakeOperationConflictException(),
            "case" => new IntakeReceiptBecameCaseException(),
            _ => new IntakeUnidentifiedClosedException()
        });

        await harness.ExecuteAsync();

        Assert.Equal(IntakeOcrState.Completed, harness.Store.Single().State);
        Assert.True(harness.Store.Single().AnalysisCompleted);
        Assert.Single(harness.Reevaluations.Requests);
    }

    [Fact]
    public async Task CrashAfterProviderCompletionQueuesOnlyTheEvaluation()
    {
        var harness = new Harness();
        var result = Harness.Completed([2, 5]);
        harness.Store.Seed(harness.Store.Single() with
        {
            State = IntakeOcrState.Completed,
            ProviderOperationId = result.ProviderOperationId,
            Result = result,
            Pages = result.PageResults,
            ResponseSha256 = result.ResponseSha256
        });

        await harness.ExecuteAsync();
        Assert.True(harness.Store.Single().AnalysisCompleted);
        Assert.Single(harness.Reevaluations.Requests);
        Assert.Equal(0, harness.Provider.Analyses);
        Assert.Equal(0, harness.Provider.Reconciliations);
    }

    [Fact]
    public async Task AThrottleHonoursTheProvidersOwnRetryAfterWhenItIsLonger()
    {
        var harness = new Harness();
        harness.Provider.OnAnalyze = () => Harness.Failure(
            IntakeOcrState.Failed,
            new(
                "ocr_provider_unavailable",
                "throttled",
                Retryable: true,
                RetryAfter: TimeSpan.FromMinutes(9)));

        await harness.ExecuteAsync();

        Assert.Equal(Now.AddMinutes(9), harness.Store.Single().RetryAtUtc);
    }

    [Fact]
    public async Task AnExhaustedRetrySchedulePutsTheOperationBeyondRetryRatherThanLooping()
    {
        var harness = new Harness(attemptCount: IntakeOcrPolicy.MaximumAttempts);
        harness.Provider.OnAnalyze = () => Harness.Failure(
            IntakeOcrState.Failed,
            new("ocr_provider_unavailable", "still down", Retryable: true));

        await harness.ExecuteAsync();

        var operation = harness.Store.Single();
        Assert.Equal(IntakeOcrState.Failed, operation.State);
        Assert.Null(operation.RetryAtUtc);
    }

    [Fact]
    public async Task AnUncertainSideEffectBecomesUnknownAndIsThenReconciledRatherThanResent()
    {
        var harness = new Harness();
        harness.Provider.OnAnalyze = () => new IntakeOcrResult(
            IntakeOcrState.Unknown,
            IntakeOcrProviderIdentity.Provider,
            IntakeOcrProviderIdentity.ModelId,
            IntakeOcrProviderIdentity.ApiVersion,
            "provider-op-1",
            Failure: new("ocr_operation_pending", "the attempt ended first", Retryable: true));

        await harness.ExecuteAsync();

        // The provider's identity for the operation is recorded even though the
        // outcome is not known, which is what makes the next attempt a lookup.
        var afterFirst = harness.Store.Single();
        Assert.Equal(IntakeOcrState.RetryScheduled, afterFirst.State);
        Assert.Equal("provider-op-1", afterFirst.ProviderOperationId);

        harness.Provider.OnReconcile = () => Harness.Completed([2, 5]);
        await harness.ExecuteAsync();

        Assert.Equal(IntakeOcrState.Completed, harness.Store.Single().State);
        // One submission, ever. The second attempt asked about the operation.
        Assert.Equal(1, harness.Provider.Analyses);
        Assert.Equal(1, harness.Provider.Reconciliations);
        Assert.Equal("provider-op-1", harness.Provider.ReconciledId);
        Assert.Single(harness.Reevaluations.Requests);
    }

    [Fact]
    public async Task ASendThatDidNotCompleteAndNamedNoOperationIsNotScheduledForAnotherAttempt()
    {
        // The uncertain case: the request went out, something broke, and the
        // provider named nothing. It may or may not have read the pages, so it
        // waits for a person rather than being tried again on a timer.
        var harness = new Harness();
        harness.Provider.OnAnalyze = () => throw new HttpRequestException("connection reset");

        await harness.ExecuteAsync();

        var operation = harness.Store.Single();
        Assert.Equal(IntakeOcrState.Unknown, operation.State);
        Assert.Null(operation.RetryAtUtc);
        Assert.Null(operation.ProviderOperationId);
        Assert.Contains("ocr_dependency_failure", operation.LastError, StringComparison.Ordinal);
        Assert.Empty(harness.Reevaluations.Requests);
    }

    [Fact]
    public async Task ASourceThatCouldNotBeOpenedIsSafeToTryAgainBecauseNothingWasSent()
    {
        var harness = new Harness();
        harness.Documents.FailToOpen = true;

        await harness.ExecuteAsync();

        var operation = harness.Store.Single();
        Assert.Equal(IntakeOcrState.RetryScheduled, operation.State);
        Assert.Equal(Now.AddSeconds(30), operation.RetryAtUtc);
        Assert.Equal(0, harness.Provider.Analyses);
    }

    [Fact]
    public async Task AnOperationRecordedAsSentWithoutAProviderIdentityStaysUnknownAndIsNeverRepeated()
    {
        var harness = new Harness(IntakeOcrState.Processing);

        await harness.ExecuteAsync();

        var operation = harness.Store.Single();
        Assert.Equal(IntakeOcrState.Unknown, operation.State);
        Assert.Contains("ocr_operation_unidentified", operation.LastError, StringComparison.Ordinal);
        Assert.Equal(0, harness.Provider.Analyses);
        Assert.Equal(0, harness.Provider.Reconciliations);
        Assert.Empty(harness.Reevaluations.Requests);
    }

    [Fact]
    public async Task AReconciliationThatCannotReachTheProviderLeavesTheOperationLookupableNotResent()
    {
        var harness = new Harness(IntakeOcrState.Unknown, providerOperationId: "provider-op-1");
        harness.Provider.OnReconcile = () => throw new HttpRequestException("no route");

        await harness.ExecuteAsync();

        var operation = harness.Store.Single();
        Assert.Equal(IntakeOcrState.RetryScheduled, operation.State);
        Assert.Equal("provider-op-1", operation.ProviderOperationId);
        Assert.Equal(0, harness.Provider.Analyses);
    }

    [Theory]
    [InlineData(new[] { 2 }, "ocr_pages_missing")]
    [InlineData(new[] { 2, 5, 9 }, "ocr_pages_unexpected")]
    public async Task AResponseThatDoesNotCoverExactlyTheSubmittedPagesFailsClosed(
        int[] returnedPages,
        string expectedCode)
    {
        var harness = new Harness();
        harness.Provider.OnAnalyze = () => Harness.Completed(returnedPages);

        await harness.ExecuteAsync();

        var operation = harness.Store.Single();
        Assert.Equal(IntakeOcrState.Failed, operation.State);
        Assert.Contains(expectedCode, operation.LastError, StringComparison.Ordinal);
        // Nothing partially accepted: no page output, and no re-analysis, so no
        // candidate and no Case can come of it.
        Assert.Empty(operation.PageResults);
        Assert.Null(operation.ResponseSha256);
        Assert.Empty(harness.Reevaluations.Requests);
    }

    [Fact]
    public async Task AResponseFromAnUnpinnedApiVersionIsRefused()
    {
        var harness = new Harness();
        harness.Provider.OnAnalyze = () => Harness.Completed([2, 5]) with { ApiVersion = "2023-07-31" };

        await harness.ExecuteAsync();

        Assert.Equal(IntakeOcrState.Failed, harness.Store.Single().State);
        Assert.Contains(
            "ocr_api_version_unexpected",
            harness.Store.Single().LastError,
            StringComparison.Ordinal);
        Assert.Empty(harness.Reevaluations.Requests);
    }

    [Fact]
    public async Task AResponseWithNoContentHashIsRefusedBecauseItCouldNeverBeEvidenced()
    {
        var harness = new Harness();
        harness.Provider.OnAnalyze = () => Harness.Completed([2, 5]) with { ResponseSha256 = null };

        await harness.ExecuteAsync();

        Assert.Equal(IntakeOcrState.Failed, harness.Store.Single().State);
        Assert.Contains(
            "ocr_response_unattributable",
            harness.Store.Single().LastError,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASourceThatNoLongerMatchesTheRecordedHashIsRefusedWithoutBeingOpened()
    {
        var harness = new Harness(sourceSha256: "00000000000000000000000000000000000000000000000000000000000000ff");

        await harness.ExecuteAsync();

        Assert.Equal(IntakeOcrState.Failed, harness.Store.Single().State);
        Assert.Contains(
            "ocr_source_unavailable",
            harness.Store.Single().LastError,
            StringComparison.Ordinal);
        Assert.Equal(0, harness.Documents.Opens);
        Assert.Equal(0, harness.Provider.Analyses);
    }

    [Fact]
    public void ARequestMustNameExactlyOneSourceAndAtLeastOnePageEachOnce()
    {
        Assert.Throws<ArgumentException>(() => IntakeOcrRequest.Validate(
            new(Guid.Empty, Guid.NewGuid(), SourceHash, 8, [1], "k")));
        Assert.Throws<ArgumentException>(() => IntakeOcrRequest.Validate(
            new(Guid.NewGuid(), Guid.Empty, SourceHash, 8, [1], "k")));
        Assert.Throws<ArgumentException>(() => IntakeOcrRequest.Validate(
            new(Guid.NewGuid(), Guid.NewGuid(), SourceHash, 8, [], "k")));
        Assert.Throws<ArgumentException>(() => IntakeOcrRequest.Validate(
            new(Guid.NewGuid(), Guid.NewGuid(), SourceHash, 8, [1, 1], "k")));
        Assert.Throws<ArgumentException>(() => IntakeOcrRequest.Validate(
            new(Guid.NewGuid(), Guid.NewGuid(), SourceHash, 8, [0], "k")));
    }

    [Fact]
    public void TheRetryScheduleIsBoundedAndRefusesToRepeatAnUnsafeFailure()
    {
        IntakeOcrFailure retryable = new("ocr_provider_unavailable", "down", Retryable: true);
        IntakeOcrFailure terminal = new("ocr_response_malformed", "nonsense", Retryable: false);

        Assert.Null(IntakeOcrPolicy.NextAttemptDelay(1, terminal));
        Assert.Null(IntakeOcrPolicy.NextAttemptDelay(1, null));
        Assert.Null(IntakeOcrPolicy.NextAttemptDelay(0, retryable));
        Assert.Null(IntakeOcrPolicy.NextAttemptDelay(IntakeOcrPolicy.MaximumAttempts, retryable));
        Assert.Equal(TimeSpan.FromSeconds(30), IntakeOcrPolicy.NextAttemptDelay(1, retryable));
        Assert.Equal(
            TimeSpan.FromHours(2),
            IntakeOcrPolicy.NextAttemptDelay(IntakeOcrPolicy.MaximumAttempts - 1, retryable));
    }

    [Fact]
    public void ADuplicatedPageInAResponseIsInconsistentRatherThanDeduplicated()
    {
        IntakeOcrRequest request = new(Guid.NewGuid(), Guid.NewGuid(), SourceHash, 8, [2], "k");
        var result = new IntakeOcrResult(
            IntakeOcrState.Completed,
            IntakeOcrProviderIdentity.Provider,
            IntakeOcrProviderIdentity.ModelId,
            IntakeOcrProviderIdentity.ApiVersion,
            "op",
            "hash",
            [new(2, "a", [], []), new(2, "b", [], [])]);

        var failure = IntakeOcrPolicy.Validate(request, result);

        Assert.Equal("ocr_pages_inconsistent", failure?.Code);
        Assert.False(failure?.Retryable);
    }

    private sealed class Harness
    {
        public Harness(
            IntakeOcrState state = IntakeOcrState.Pending,
            string? providerOperationId = null,
            int attemptCount = 0,
            string? sourceSha256 = null,
            IntakeSourceChannel sourceChannel = IntakeSourceChannel.ManualUpload,
            IntakeDecision decision = IntakeDecision.OcrRequired,
            Guid? caseId = null,
            long? manualAssociationVersion = null,
            MailRouteEvaluationResult? mailRoute = null,
            bool withSecondScan = false)
        {
            SourceAssetId = Guid.NewGuid();
            Receipt = BuildReceipt(SourceAssetId, sourceChannel, decision, caseId) with
            {
                ManualAssociationVersion = manualAssociationVersion,
                MailRouteDecision = mailRoute
            };
            if (withSecondScan)
            {
                Receipt = Receipt with
                {
                    Assets =
                    [
                        .. Receipt.AssetRecords,
                        new(
                            Guid.NewGuid(),
                            "uploaded second.pdf",
                            "second.pdf",
                            "application/pdf",
                            IntakeAssetKind.Attachment,
                            IntakeAssetDisposition.Attachment,
                            3,
                            new string('c', 64),
                            "storage/1",
                            null,
                            null,
                            null,
                            null)
                    ],
                    OcrCandidates =
                    [
                        new("uploaded instruction.pdf", 2),
                        new("uploaded instruction.pdf", 5),
                        new("uploaded second.pdf", 1)
                    ]
                };
            }

            WorkItemId = Guid.NewGuid();
            Store.Seed(new(
                WorkItemId,
                Receipt.Id,
                SourceAssetId,
                sourceSha256 ?? SourceHash,
                SourceBytes.Length,
                [2, 5],
                "ocr-1",
                state,
                1,
                providerOperationId,
                AttemptCount: attemptCount,
                AnalysisCompleted: state == IntakeOcrState.Completed));
            Command = new ProcessIntakeOcr(
                Store,
                Provider,
                Documents,
                Reevaluations,
                new RecordThirdPartyReportReading(Reports, new FixedTime(Now)),
                new FakeReceipts(Receipt),
                new FixedTime(Now),
                new RecogniseFiledOriginalReport(Recognition, OriginalReports));
        }

        public Guid WorkItemId { get; }

        public Guid SourceAssetId { get; }

        public IntakeReceipt Receipt { get; }

        public FakeStore Store { get; } = new();

        public FakeProvider Provider { get; } = new();

        public FakeDocuments Documents { get; } = new();

        public FakeReevaluations Reevaluations { get; } = new();

        public RecordingAnalysisStore Reports { get; } = new();

        public FakeRecognitionStore Recognition { get; } = new();

        public FakeOriginalReports OriginalReports { get; } = new();

        public ProcessIntakeOcr Command { get; }

        public Task ExecuteAsync() => Command.ExecuteAsync(WorkItemId, CancellationToken.None);

        public static IntakeOcrResult Completed(IReadOnlyList<int> pages, string? text = null) => new(
            IntakeOcrState.Completed,
            IntakeOcrProviderIdentity.Provider,
            IntakeOcrProviderIdentity.ModelId,
            IntakeOcrProviderIdentity.ApiVersion,
            "provider-op-1",
            ResponseHash,
            [.. pages.Select(page => new IntakeOcrPage(page, text ?? $"page {page}", [], []))]);

        public static IntakeOcrResult Failure(IntakeOcrState state, IntakeOcrFailure failure) => new(
            state,
            IntakeOcrProviderIdentity.Provider,
            IntakeOcrProviderIdentity.ModelId,
            IntakeOcrProviderIdentity.ApiVersion,
            Failure: failure);
    }

    private static IntakeReceipt BuildReceipt(
        Guid sourceAssetId,
        IntakeSourceChannel sourceChannel = IntakeSourceChannel.ManualUpload,
        IntakeDecision decision = IntakeDecision.OcrRequired,
        Guid? caseId = null) =>
        new(
            Guid.NewGuid(),
            "instruction.pdf",
            "application/pdf",
            SourceBytes.Length,
            SourceHash,
            new IntakeSourceIdentity(sourceChannel, Guid.NewGuid().ToString("N")),
            Now,
            Now,
            decision,
            "Recorded by the pipeline.",
            [],
            [],
            null,
            [],
            null,
            null,
            false,
            "intake_source_reader",
            "1",
            null,
            null,
            [
                new IntakeAssetRecord(
                    sourceAssetId,
                    "uploaded instruction.pdf",
                    "instruction.pdf",
                    "application/pdf",
                    IntakeAssetKind.Source,
                    IntakeAssetDisposition.Source,
                    SourceBytes.Length,
                    SourceHash,
                    "storage/0",
                    null,
                    null,
                    null,
                    null)
            ],
            Version: 7,
            AcceptedCaseId: caseId);

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    /// <summary>
    /// An in-memory operation store that behaves like the durable one where it
    /// matters: every write is optimistic on the recorded version, so a stale
    /// caller loses instead of overwriting.
    /// </summary>
    private sealed class FakeStore : IIntakeOcrOperationStore
    {
        private readonly Dictionary<Guid, IntakeOcrOperation> operations = [];

        public void Seed(IntakeOcrOperation operation) => this.operations[operation.Id] = operation;

        public IntakeOcrOperation Single() => this.operations.Values.Single();

        /// <summary>Whether an evaluation OCR queued left the receipt as it stands, unchanged since.</summary>
        public bool Released { get; set; }

        public Task<bool> IsReleasedAsync(Guid receiptId, CancellationToken cancellationToken) =>
            Task.FromResult(Released);

        public Task<IntakeOcrOperation?> FindAsync(Guid operationId, CancellationToken cancellationToken) =>
            Task.FromResult(this.operations.TryGetValue(operationId, out var operation) ? operation : null);

        public Task<IntakeOcrOperation?> FindCompletedBySourceAsync(string sourceSha256, CancellationToken cancellationToken) =>
            Task.FromResult(this.operations.Values
                .Where(item => item.State == IntakeOcrState.Completed && item.Result is not null
                    && string.Equals(item.SourceSha256, sourceSha256, StringComparison.OrdinalIgnoreCase))
                .OrderBy(item => item.Id)
                .FirstOrDefault());

        // No person re-queued anything here, so a Failed operation stays terminal.
        public Task<IntakeOcrOperation?> ResumeRequestedRetryAsync(
            Guid operationId,
            long expectedVersion,
            CancellationToken cancellationToken) =>
            Task.FromResult<IntakeOcrOperation?>(null);

        public Task<IntakeOcrOperation> BeginAsync(
            Guid operationId,
            IntakeOcrRequest request,
            CancellationToken cancellationToken)
        {
            IntakeOcrRequest.Validate(request);
            if (this.operations.TryGetValue(operationId, out var existing))
            {
                return Task.FromResult(existing);
            }

            return Task.FromResult(Apply(
                new(
                    operationId,
                    request.IntakeReceiptId,
                    request.IntakeAssetId,
                    request.SourceSha256,
                    request.SourceContentLength,
                    [.. request.QualifiedPages.Order()],
                    request.OperationKey,
                    IntakeOcrState.Pending,
                    1),
                operation => operation));
        }

        public Task<IntakeOcrOperation> RecordSubmitAttemptAsync(
            Guid operationId,
            long expectedVersion,
            DateTimeOffset attemptedAtUtc,
            CancellationToken cancellationToken) =>
            Task.FromResult(Update(operationId, expectedVersion, operation => operation with
            {
                State = IntakeOcrState.Processing,
                SubmitAttemptedAtUtc = attemptedAtUtc,
                RetryAtUtc = null
            }));

        public Task<IntakeOcrOperation> RecordSubmittedAsync(
            Guid operationId,
            long expectedVersion,
            string providerOperationId,
            DateTimeOffset submittedAtUtc,
            CancellationToken cancellationToken) =>
            Task.FromResult(Update(
                operationId,
                expectedVersion,
                operation => operation with
                {
                    ProviderOperationId = providerOperationId,
                    SubmittedAtUtc = submittedAtUtc,
                    State = IntakeOcrState.Processing,
                    RetryAtUtc = null
                }));

        public Task<IntakeOcrOperation> CompleteAsync(
            Guid operationId,
            long expectedVersion,
            IntakeOcrResult result,
            CancellationToken cancellationToken) =>
            Task.FromResult(Update(
                operationId,
                expectedVersion,
                operation => operation with
                {
                    State = IntakeOcrState.Completed,
                    ProviderOperationId = result.ProviderOperationId ?? operation.ProviderOperationId,
                    ResponseSha256 = result.ResponseSha256,
                    Pages = result.PageResults,
                    Result = result,
                    LastError = null,
                    RetryAtUtc = null
                }));

        public Task<IntakeOcrOperation> CompleteAnalysisAsync(Guid operationId, long expectedVersion, CancellationToken cancellationToken) =>
            Task.FromResult(Update(operationId, expectedVersion, operation => operation with
            {
                State = IntakeOcrState.Completed,
                AnalysisCompleted = true,
                LastError = null,
                RetryAtUtc = null
            }));

        public Task<IntakeOcrOperation> RecordOutcomeAsync(
            Guid operationId,
            long expectedVersion,
            IntakeOcrState state,
            IntakeOcrFailure failure,
            DateTimeOffset? retryAtUtc,
            CancellationToken cancellationToken) =>
            Task.FromResult(Update(
                operationId,
                expectedVersion,
                operation => operation with
                {
                    State = state,
                    LastError = $"{failure.Code}: {failure.Reason}",
                    RetryAtUtc = retryAtUtc,
                    AttemptCount = operation.AttemptCount + 1
                }));

        private IntakeOcrOperation Update(
            Guid operationId,
            long expectedVersion,
            Func<IntakeOcrOperation, IntakeOcrOperation> apply)
        {
            if (!this.operations.TryGetValue(operationId, out var operation)
                || operation.Version != expectedVersion)
            {
                throw new IntakeOcrOperationConflictException();
            }

            return Apply(apply(operation), value => value with { Version = operation.Version + 1 });
        }

        private IntakeOcrOperation Apply(
            IntakeOcrOperation operation,
            Func<IntakeOcrOperation, IntakeOcrOperation> version)
        {
            var stored = version(operation);
            this.operations[stored.Id] = stored;
            return stored;
        }
    }

    private sealed class FakeProvider : IIntakeOcrProvider
    {
        public Func<IntakeOcrResult>? OnAnalyze { get; set; }

        public Func<IntakeOcrResult>? OnReconcile { get; set; }

        public int Analyses { get; private set; }

        public int Reconciliations { get; private set; }

        public string? ReconciledId { get; private set; }

        public Task<IntakeOcrResult> AnalyzeAsync(
            IntakeOcrRequest request,
            Stream content,
            Func<string, Task> onAccepted,
            CancellationToken cancellationToken)
        {
            IntakeOcrRequest.Validate(request);
            Analyses++;
            var result = OnAnalyze?.Invoke()
                ?? throw new InvalidOperationException("No submission was expected.");
            return AcceptedAsync(result, onAccepted);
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
            ReconciledId = providerOperationId;
            return Task.FromResult(OnReconcile?.Invoke()
                ?? throw new InvalidOperationException("No reconciliation was expected."));
        }
    }

    private sealed class FakeDocuments : IReadLogicalDocumentVersion
    {
        public int Opens { get; private set; }

        public List<ReadLogicalDocumentVersionRequest> Requests { get; } = [];

        public bool FailToOpen { get; set; }

        /// <summary>The next open is refused with this, once.</summary>
        public Exception? NextFailure { get; set; }

        public Task<LogicalDocumentContent> OpenAsync(
            ReadLogicalDocumentVersionRequest request,
            CancellationToken cancellationToken)
        {
            Opens++;
            Requests.Add(request);
            if (FailToOpen)
            {
                throw new IOException("The retained asset is not available.");
            }
            if (NextFailure is { } failure)
            {
                NextFailure = null;
                throw failure;
            }

            if (!string.Equals(request.ExpectedSha256, SourceHash, StringComparison.OrdinalIgnoreCase)
                || request.ExpectedContentLength != SourceBytes.Length)
            {
                throw new InvalidOperationException("The expected identity does not match.");
            }

            return Task.FromResult(new LogicalDocumentContent(
                new MemoryStream(SourceBytes, writable: false),
                null,
                null,
                request.IntakeAssetId,
                SourceHash,
                SourceBytes.Length,
                "instruction.pdf",
                "application/pdf"));
        }
    }

    private sealed class FakeReceipts(IntakeReceipt receipt) : IIntakeReceiptQueries
    {
        public Task<IntakeReceipt?> GetAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult(id == receipt.Id ? receipt : null);

    }

    private sealed class RecordingAnalysisStore : IRetainedInstructionAnalysisStore
    {
        public List<RetainedInstructionAnalysis> Records { get; } = [];

        public Task<RetainedInstructionAnalysis?> FindByOperationKeyAsync(
            string operationKey,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Records.FirstOrDefault(item =>
                string.Equals(item.OperationKey, operationKey, StringComparison.Ordinal)));

        public Task<(RetainedInstructionAnalysis Analysis, bool IsReplay)> RecordAsync(
            RetainedInstructionAnalysis analysis,
            CancellationToken cancellationToken = default)
        {
            var existing = Records.FirstOrDefault(item =>
                string.Equals(item.OperationKey, analysis.OperationKey, StringComparison.Ordinal));
            if (existing is not null)
            {
                return Task.FromResult((existing, true));
            }

            Records.Add(analysis);
            return Task.FromResult((analysis, false));
        }
    }

    /// <summary>A Case that awaits its original report; whether the receipt's file is filed on it yet is the test's choice.</summary>
    private sealed class FakeRecognitionStore : IRecogniseOriginalReportStore
    {
        public bool Filed { get; set; } = true;

        public List<RecordRecognisedOriginalReport> Recorded { get; } = [];

        public Task<FiledOriginalReportCandidates> FindAwaitingCandidatesAsync(
            Guid caseId, Guid receiptId, IReadOnlyCollection<FiledOriginalReportLookup> assets,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new FiledOriginalReportCandidates(
                true,
                Filed
                    ? [.. assets.Select(asset => new FiledOriginalReportCandidate(asset.IntakeAssetId, Guid.NewGuid(), Guid.NewGuid()))]
                    : []));

        public Task<OriginalReportRecorded?> RecordRecognisedAsync(
            RecordRecognisedOriginalReport command, OriginalReportReading reading,
            CancellationToken cancellationToken = default)
        {
            Recorded.Add(command);
            return Task.FromResult<OriginalReportRecorded?>(new(command.CaseId, command.DocumentOccurrenceId, "report.pdf", 2));
        }

        public Task FileRecognisedReportsAsOtherAsync(
            FileRecognisedReportsAsOther command, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class FakeOriginalReports : IReadOriginalReport
    {
        public bool Recognise { get; set; } = true;

        public Task<OriginalReportReading?> ForIntakeAsync(Guid receiptId, Guid standaloneAuditEvidenceId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<OriginalReportReading?> ForDocumentAsync(ActionActor actor, Guid caseId, Guid occurrenceId, Guid versionId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<OriginalReportRecognition> RecogniseFiledAssetAsync(Guid receiptId, IntakeAssetRecord asset, CancellationToken cancellationToken) =>
            Task.FromResult(Recognise
                ? new OriginalReportRecognition(
                    OriginalReportRecognitionOutcome.Recognised,
                    new(asset.ContentHash, "Connexus Vehicle Assessors", "2026-03-09", "unroadworthy", "repairable", false))
                : new OriginalReportRecognition(OriginalReportRecognitionOutcome.NotRecognised));
    }

    private sealed class FakeReevaluations : IIntakeMutationStore
    {
        public List<ReevaluateIntakeRequest> Requests { get; } = [];

        public Queue<Exception> Failures { get; } = new();

        public Task<IntakeReceipt> ScheduleReevaluationAsync(
            ReevaluateIntakeRequest request, DateTimeOffset occurredAtUtc, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Failures.TryDequeue(out var failure)
                ? Task.FromException<IntakeReceipt>(failure)
                : Task.FromResult<IntakeReceipt>(null!);
        }

        public Task<IntakeReceipt> ScheduleOcrRetryAsync(
            RetryIntakeOcrRequest request, DateTimeOffset occurredAtUtc, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IntakeReceipt> ResolveAsync(
            ResolveIntakeRequest request, DateTimeOffset occurredAtUtc, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task LinkAsync(
            LinkIntakeRequest request, DateTimeOffset occurredAtUtc, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task LinkGroupAsync(
            LinkIntakeGroupRequest request, DateTimeOffset occurredAtUtc, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task ReverseLinkAsync(
            ReverseIntakeLinkRequest request, DateTimeOffset occurredAtUtc, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<long> AutoLinkAsync(
            AutomaticIntakeLinkRequest request, DateTimeOffset occurredAtUtc, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
