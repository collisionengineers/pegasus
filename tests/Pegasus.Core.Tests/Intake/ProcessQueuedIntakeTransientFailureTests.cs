using System.Net;
using System.Reflection;
using Pegasus.Core.Custody;
using Pegasus.Core.Intake;
using Pegasus.Core.Triage;

namespace Pegasus.Core.Tests.Intake;

public sealed class ProcessQueuedIntakeTransientFailureTests
{
    private static readonly DateTimeOffset FixedUtcNow =
        new(2031, 12, 4, 10, 14, 50, TimeSpan.Zero);

    [Fact]
    public async Task ATransientProcessingFailureLogsItsCauseAndSchedulesRetryWithUnchangedBackoff()
    {
        var stagedReceiptId = Guid.NewGuid();
        var workItemId = Guid.NewGuid();
        var receiptId = Guid.NewGuid();
        var thrown = new IntakeDependencyUnavailableException(
            "Transient SQL timeout while reading staged intake.",
            new TimeoutException("Execution Timeout Expired."));
        var (processor, workStore, failureLog) = CreateSut(
            stagedReceiptId,
            workItemId,
            receiptId,
            attemptCount: 1,
            thrown);

        var result = await processor.ProcessAsync(stagedReceiptId, CancellationToken.None);

        Assert.Equal(QueuedIntakeProcessingOutcome.RetryScheduled, result.Outcome);
        var retry = Assert.Single(workStore.Retries);
        Assert.Equal(workItemId, retry.WorkItemId);
        Assert.Equal(FixedUtcNow.Add(ProcessQueuedIntake.RetryDelays[0]), retry.DueAtUtc);
        Assert.Equal("intake_processing_failure", retry.FailureCode);
        Assert.False(retry.Terminal);

        var logged = Assert.Single(failureLog.Entries);
        Assert.Equal(stagedReceiptId, logged.StagedReceiptId);
        Assert.Equal(workItemId, logged.WorkItemId);
        Assert.Equal(receiptId, logged.ProcessedReceiptId);
        Assert.Equal(1, logged.AttemptCount);
        Assert.Equal(ProcessQueuedIntake.RetryDelays.Length, logged.MaxAttempts);
        Assert.Equal("intake_processing_failure", logged.FailureCode);
        Assert.False(logged.Terminal);
        Assert.Same(thrown, logged.Exception);
    }

    /// <summary>
    /// Another copy of the e-mail committed first, or the matching evidence
    /// moved under the link: the next attempt links it, so the work is retried
    /// and not failed.
    /// </summary>
    [Fact]
    public async Task AnAssociationConflictIsRetriedNotFailed()
    {
        var stagedReceiptId = Guid.NewGuid();
        var (processor, workStore, _) = CreateSut(
            stagedReceiptId,
            Guid.NewGuid(),
            Guid.NewGuid(),
            attemptCount: 1,
            new IntakeAssociationConflictException(IntakeAssociationMessages.AlreadyHasCase));

        var result = await processor.ProcessAsync(stagedReceiptId, CancellationToken.None);

        Assert.Equal(QueuedIntakeProcessingOutcome.RetryScheduled, result.Outcome);
        var retry = Assert.Single(workStore.Retries);
        Assert.Equal(FixedUtcNow.Add(ProcessQueuedIntake.RetryDelays[0]), retry.DueAtUtc);
        Assert.False(retry.Terminal);
    }

    [Fact]
    public async Task AConfirmedMissingHoldingFolderParksWithoutSpendingAnAttempt()
    {
        var stagedReceiptId = Guid.NewGuid();
        var workItemId = Guid.NewGuid();
        var receiptId = Guid.NewGuid();
        var thrown = new HoldingFolderNotFoundException(
            new HttpRequestException("synthetic Box 404", null, HttpStatusCode.NotFound));
        var (processor, workStore, failureLog) = CreateSut(
            stagedReceiptId,
            workItemId,
            receiptId,
            attemptCount: 5,
            thrown);

        var result = await processor.ProcessAsync(stagedReceiptId, CancellationToken.None);

        Assert.Equal(QueuedIntakeProcessingOutcome.RetryScheduled, result.Outcome);
        var parked = Assert.Single(workStore.Parks);
        Assert.Equal(workItemId, parked.WorkItemId);
        Assert.Equal("lease-token", parked.LeaseToken);
        Assert.Equal(0, parked.ObservedLinkStamp);
        Assert.Equal(FixedUtcNow, parked.NowUtc);
        Assert.Empty(workStore.Retries);
        var logged = Assert.Single(failureLog.Entries);
        Assert.Equal(HoldingFolderNotFoundException.FailureCode, logged.FailureCode);
        Assert.False(logged.Terminal);
        Assert.Same(thrown, logged.Exception);
    }

    [Fact]
    public async Task AFinalAttemptTransientFailureLogsAsTerminalWithoutChangingFailureCodeOrOutcome()
    {
        var stagedReceiptId = Guid.NewGuid();
        var workItemId = Guid.NewGuid();
        var receiptId = Guid.NewGuid();
        var thrown = new IntakeArtifactRetentionException(new IOException("Transient blob unavailability."));
        var finalAttempt = ProcessQueuedIntake.RetryDelays.Length;
        var (processor, workStore, failureLog) = CreateSut(
            stagedReceiptId,
            workItemId,
            receiptId,
            attemptCount: finalAttempt,
            thrown);

        var result = await processor.ProcessAsync(stagedReceiptId, CancellationToken.None);

        Assert.Equal(QueuedIntakeProcessingOutcome.Failed, result.Outcome);
        var retry = Assert.Single(workStore.Retries);
        Assert.Equal(workItemId, retry.WorkItemId);
        Assert.Equal(FixedUtcNow, retry.DueAtUtc);
        Assert.Equal("artifact_retention_failure", retry.FailureCode);
        Assert.True(retry.Terminal);

        var logged = Assert.Single(failureLog.Entries);
        Assert.Equal(stagedReceiptId, logged.StagedReceiptId);
        Assert.Equal(workItemId, logged.WorkItemId);
        Assert.Equal(receiptId, logged.ProcessedReceiptId);
        Assert.Equal(finalAttempt, logged.AttemptCount);
        Assert.Equal(ProcessQueuedIntake.RetryDelays.Length, logged.MaxAttempts);
        Assert.Equal("artifact_retention_failure", logged.FailureCode);
        Assert.True(logged.Terminal);
        Assert.Same(thrown, logged.Exception);
    }

    [Fact]
    public async Task AThrowingFailureLogStillPersistsTheRetryAndReturnsRetryScheduled()
    {
        var stagedReceiptId = Guid.NewGuid();
        var workItemId = Guid.NewGuid();
        var receiptId = Guid.NewGuid();
        var (processor, workStore, failureLog) = CreateSut(
            stagedReceiptId,
            workItemId,
            receiptId,
            attemptCount: 1,
            new IntakeDependencyUnavailableException("Transient SQL timeout while reading staged intake."));
        failureLog.ExceptionToThrow = new InvalidOperationException("Logger provider failed.");

        var result = await processor.ProcessAsync(stagedReceiptId, CancellationToken.None);

        Assert.Equal(QueuedIntakeProcessingOutcome.RetryScheduled, result.Outcome);
        var retry = Assert.Single(workStore.Retries);
        Assert.Equal(workItemId, retry.WorkItemId);
        Assert.Equal(FixedUtcNow.Add(ProcessQueuedIntake.RetryDelays[0]), retry.DueAtUtc);
        Assert.Equal("intake_processing_failure", retry.FailureCode);
        Assert.False(retry.Terminal);
    }

    [Fact]
    public async Task AThrowingFailureLogStillPersistsTheTerminalFailureAndReturnsFailed()
    {
        var stagedReceiptId = Guid.NewGuid();
        var workItemId = Guid.NewGuid();
        var receiptId = Guid.NewGuid();
        var (processor, workStore, failureLog) = CreateSut(
            stagedReceiptId,
            workItemId,
            receiptId,
            attemptCount: ProcessQueuedIntake.RetryDelays.Length,
            new IntakeArtifactRetentionException(new IOException("Transient blob unavailability.")));
        failureLog.ExceptionToThrow = new InvalidOperationException("Logger provider failed.");

        var result = await processor.ProcessAsync(stagedReceiptId, CancellationToken.None);

        Assert.Equal(QueuedIntakeProcessingOutcome.Failed, result.Outcome);
        var retry = Assert.Single(workStore.Retries);
        Assert.Equal(workItemId, retry.WorkItemId);
        Assert.Equal(FixedUtcNow, retry.DueAtUtc);
        Assert.Equal("artifact_retention_failure", retry.FailureCode);
        Assert.True(retry.Terminal);
    }

    [Theory]
    [InlineData("retry", false, QueuedIntakeProcessingOutcome.RetryScheduled)]
    [InlineData("terminal", true, QueuedIntakeProcessingOutcome.Failed)]
    public async Task ACancellationThrownByTheFailureLogStillReturnsThePersistedOutcome(
        string scenario,
        bool terminalAttempt,
        QueuedIntakeProcessingOutcome expectedOutcome)
    {
        _ = scenario;
        var stagedReceiptId = Guid.NewGuid();
        var workItemId = Guid.NewGuid();
        var receiptId = Guid.NewGuid();
        var (processor, workStore, failureLog) = CreateSut(
            stagedReceiptId,
            workItemId,
            receiptId,
            attemptCount: terminalAttempt ? ProcessQueuedIntake.RetryDelays.Length : 1,
            new IntakeDependencyUnavailableException("Transient SQL timeout."));
        failureLog.ExceptionToThrow = new OperationCanceledException();

        var result = await processor.ProcessAsync(stagedReceiptId, CancellationToken.None);

        Assert.Equal(expectedOutcome, result.Outcome);
        var retry = Assert.Single(workStore.Retries);
        Assert.Equal(terminalAttempt, retry.Terminal);
    }

    [Fact]
    public async Task AFailureLogExceptionWithACancelledTokenAfterPersistenceStillReturnsThePersistedOutcome()
    {
        var stagedReceiptId = Guid.NewGuid();
        var workItemId = Guid.NewGuid();
        var receiptId = Guid.NewGuid();
        using var cancellation = new CancellationTokenSource();
        var (processor, workStore, failureLog) = CreateSut(
            stagedReceiptId,
            workItemId,
            receiptId,
            attemptCount: 1,
            new IntakeDependencyUnavailableException("Transient SQL timeout."));
        failureLog.ExceptionToThrow = new InvalidOperationException("Logger provider failed.");
        workStore.OnRetry = () => cancellation.Cancel();

        var result = await processor.ProcessAsync(stagedReceiptId, cancellation.Token);

        Assert.Equal(QueuedIntakeProcessingOutcome.RetryScheduled, result.Outcome);
        var retry = Assert.Single(workStore.Retries);
        Assert.False(retry.Terminal);
    }

    private static (
        ProcessQueuedIntake Processor,
        WorkStoreState WorkStore,
        RecordingFailureLog FailureLog) CreateSut(
        Guid stagedReceiptId,
        Guid workItemId,
        Guid receiptId,
        int attemptCount,
        Exception exceptionToThrow)
    {
        var workItem = new IntakeWorkItem(
            workItemId,
            stagedReceiptId,
            "manual-upload:test:0",
            IntakeWorkState.Processing,
            attemptCount,
            FixedUtcNow,
            "lease-token",
            FixedUtcNow.AddMinutes(5),
            receiptId,
            FailureCode: null,
            HasPendingEvaluation: true);
        var stagedReceipt = new IntakeStagedReceipt(
            stagedReceiptId,
            "estimate.pdf",
            "application/pdf",
            128,
            new string('A', 64),
            new IntakeSourceIdentity(IntakeSourceChannel.ManualUpload, "test-group:0"),
            FixedUtcNow,
            "staff:test",
            "staging/test",
            FixedUtcNow);

        var workStoreState = new WorkStoreState();
        var workProxy = ProxyStub.For<IIntakeWorkStore>((method, args) => method switch
        {
            nameof(IIntakeWorkStore.ClaimProcessingAsync) =>
                Task.FromResult<(IntakeWorkItem WorkItem, IntakeStagedReceipt Receipt)?>((workItem, stagedReceipt)),
            nameof(IIntakeWorkStore.RetryProcessingAsync) =>
                RecordRetry(workStoreState, args),
            nameof(IIntakeWorkStore.ParkProcessingAsync) =>
                RecordPark(workStoreState, args),
            _ => throw new NotSupportedException($"Unexpected call to IIntakeWorkStore.{method}")
        });

        var receiptQueriesProxy = ProxyStub.For<IIntakeReceiptQueries>((method, _) => method switch
        {
            nameof(IIntakeReceiptQueries.GetAsync) => Task.FromException<IntakeReceipt?>(exceptionToThrow),
            _ => throw new NotSupportedException($"Unexpected call to IIntakeReceiptQueries.{method}")
        });

        var failureLog = new RecordingFailureLog();
        var processor = new ProcessQueuedIntake(
            workProxy,
            ProxyStub.For<IIntakeArtifactStore>(NotSupported),
            null!,
            receiptQueriesProxy,
            ProxyStub.For<ICreateTriageFromIntake>(NotSupported),
            ProxyStub.For<ITriagePrincipalGate>(NotSupported),
            ProxyStub.For<IAutomaticCaseAssociationStore>(NotSupported),
            ProxyStub.For<IAllocateIntake>(NotSupported),
            new FixedTimeProvider(FixedUtcNow),
            ProxyStub.For<IIntakeOcrOperationStore>(NotSupported),
            failureLog: failureLog);

        return (processor, workStoreState, failureLog);
    }

    private static Task RecordRetry(WorkStoreState state, object?[] args)
    {
        state.Retries.Add(new(
            (Guid)args[0]!,
            (string)args[1]!,
            (DateTimeOffset)args[2]!,
            (string)args[3]!,
            (bool)args[4]!));
        state.OnRetry?.Invoke();
        return Task.CompletedTask;
    }

    private static Task RecordPark(WorkStoreState state, object?[] args)
    {
        state.Parks.Add(new(
            (Guid)args[0]!,
            (string)args[1]!,
            (long)args[2]!,
            (DateTimeOffset)args[3]!));
        return Task.CompletedTask;
    }

    private static object? NotSupported(string method, object?[] args) =>
        throw new NotSupportedException($"Unexpected call to {method}");

    private sealed class WorkStoreState
    {
        public List<RecordedRetry> Retries { get; } = [];

        public List<RecordedPark> Parks { get; } = [];

        public Action? OnRetry { get; set; }
    }

    private sealed record RecordedRetry(
        Guid WorkItemId,
        string LeaseToken,
        DateTimeOffset DueAtUtc,
        string FailureCode,
        bool Terminal);

    private sealed record RecordedPark(
        Guid WorkItemId,
        string LeaseToken,
        long ObservedLinkStamp,
        DateTimeOffset NowUtc);

    private sealed class RecordingFailureLog : IIntakeProcessingFailureLog
    {
        public List<LoggedFailure> Entries { get; } = [];

        public Exception? ExceptionToThrow { get; set; }

        public void TransientFailure(
            Guid stagedReceiptId,
            Guid workItemId,
            Guid? processedReceiptId,
            int attemptCount,
            int maxAttempts,
            string failureCode,
            bool terminal,
            Exception exception)
        {
            if (ExceptionToThrow is not null)
            {
                throw ExceptionToThrow;
            }

            Entries.Add(new(stagedReceiptId, workItemId, processedReceiptId, attemptCount, maxAttempts, failureCode, terminal, exception));
        }

        // Queued processing never files through the replay sweep.
        public void CaseFilingFailure(
            Guid receiptId,
            Guid caseId,
            long associationVersion,
            int attempt,
            int maxAttempts,
            string failureCode,
            bool terminal,
            IReadOnlyList<CaseFilingFailureCause> causes) =>
            throw new InvalidOperationException("Queued processing logs no Case-filing replay failure.");
    }

    private sealed record LoggedFailure(
        Guid StagedReceiptId,
        Guid WorkItemId,
        Guid? ProcessedReceiptId,
        int AttemptCount,
        int MaxAttempts,
        string FailureCode,
        bool Terminal,
        Exception Exception);

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    public class ProxyStub : DispatchProxy
    {
        private Func<string, object?[], object?>? handler;

        public static T For<T>(Func<string, object?[], object?> handler)
            where T : class
        {
            var proxy = Create<T, ProxyStub>();
            ((ProxyStub)(object)proxy).handler = handler;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            handler!(targetMethod!.Name, args ?? []);
    }
}
