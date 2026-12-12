using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Custody;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.ThirdPartyReports;
using Pegasus.Infrastructure.Persistence;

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
    public async Task ASubmittedOperationCompletesOnceAndReanalysesOnce()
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
        // The fixture receipt needs no Principal from OCR (it is NeedsSorting with
        // a hand-seeded operation), so the instruction reader has nothing to do;
        // the OCR text is recorded as the report reading, once.
        Assert.Empty(harness.Analysis.Requests);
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
        // The fixture receipt needs no Principal from OCR (it is NeedsSorting with
        // a hand-seeded operation), so the instruction reader has nothing to do;
        // the OCR text is recorded as the report reading, once.
        Assert.Empty(harness.Analysis.Requests);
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
        // The fixture receipt needs no Principal from OCR (it is NeedsSorting with
        // a hand-seeded operation), so the instruction reader has nothing to do;
        // the OCR text is recorded as the report reading, once.
        Assert.Empty(harness.Analysis.Requests);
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
        // The fixture receipt needs no Principal from OCR (it is NeedsSorting with
        // a hand-seeded operation), so the instruction reader has nothing to do;
        // the OCR text is recorded as the report reading, once.
        Assert.Empty(harness.Analysis.Requests);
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
        Assert.Empty(harness.Analysis.Requests);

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
        Assert.Empty(harness.Analysis.Requests);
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
        Assert.Empty(harness.Analysis.Requests);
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
                Analysis,
                services.GetRequiredService<RecordThirdPartyReportReading>(),
                services.GetRequiredService<IIntakeReceiptQueries>(),
                TimeProvider.System);
        }

        public Guid WorkItemId { get; }

        public IntakeOcrRequest Request { get; }

        public IDbContextFactory<PegasusDbContext> ContextFactory { get; }

        public EfIntakeOcrOperationStore Store { get; }

        public FakeProvider Provider { get; } = new();

        public RecordingAnalysis Analysis { get; } = new();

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
                Analysis,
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

    private sealed class RecordingAnalysis : IAnalyzeRetainedInstruction
    {
        public List<AnalyzeRetainedInstructionRequest> Requests { get; } = [];

        public Task<AnalyzeRetainedInstructionResult> ExecuteAsync(
            AnalyzeRetainedInstructionRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(new AnalyzeRetainedInstructionResult(
                RetainedInstructionAnalysisOutcome.NoProfile,
                null,
                "no profile matched the fixture",
                [],
                false));
        }
    }

}
