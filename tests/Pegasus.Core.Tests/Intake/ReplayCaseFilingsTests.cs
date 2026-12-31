using System.Security.Cryptography;
using Pegasus.Core.Custody;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;

namespace Pegasus.Core.Tests.Intake;

/// <summary>
/// The Case-filing replay calls the filer directly, records its own history
/// and never writes the receipt's work item: it has no work store at all.
/// </summary>
public sealed class ReplayCaseFilingsTests
{
    private static readonly DateTimeOffset Now = new(2031, 6, 1, 9, 0, 0, TimeSpan.Zero);

    /// <summary>The bytes every retained fixture file holds, and their hash.</summary>
    private static readonly byte[] Content = [0x61, 0x62, 0x63];
    private static readonly string ContentHash = Convert.ToHexString(SHA256.HashData(Content));

    [Theory]
    [InlineData("transient-1", 0, nameof(TimeoutException), CaseFilingReplayEvent.Failed, "intake_processing_failure")]
    [InlineData("transient-5", 4, nameof(TimeoutException), CaseFilingReplayEvent.Exhausted, "intake_processing_failure")]
    [InlineData("terminal", 0, nameof(InvalidOperationException), CaseFilingReplayEvent.Exhausted, "unexpected_intake_processing_failure")]
    [InlineData("relinked", 0, nameof(IntakeOperationConflictException), CaseFilingReplayEvent.Failed, "intake_processing_failure")]
    [InlineData("missing-file", 0, nameof(FileNotFoundException), CaseFilingReplayEvent.Failed, "intake_processing_failure")]
    [InlineData("bad-input", 0, nameof(InvalidDataException), CaseFilingReplayEvent.Exhausted, "invalid_intake_data")]
    public async Task AFailedAttemptIsRecordedAndBoundedByTheLivePathsAttempts(
        string row,
        int priorFailures,
        string fault,
        CaseFilingReplayEvent expected,
        string failureCode)
    {
        Assert.NotEmpty(row);
        var harness = new Harness();
        var candidate = harness.Add(failedAttempts: priorFailures,
            lastFailedAtUtc: priorFailures == 0 ? null : Now.AddHours(-3));
        harness.Promotion.Fault = fault switch
        {
            nameof(TimeoutException) => new TimeoutException("The filing connection timed out."),
            nameof(IntakeOperationConflictException) => new IntakeOperationConflictException(),
            nameof(FileNotFoundException) => new FileNotFoundException("The retained file is unavailable."),
            nameof(InvalidDataException) => new InvalidDataException("The automatic Case evidence plan is invalid."),
            _ => new InvalidOperationException("The promotion plan cannot be read.")
        };

        var result = await harness.Sweep.ExecuteAsync(5);

        var record = Assert.Single(harness.Store.Records);
        Assert.Equal(expected, record.Kind);
        Assert.Equal(priorFailures + 1, record.Attempt);
        Assert.Equal(failureCode, record.FailureCode);
        Assert.Equal(Now, record.OccurredAtUtc);
        Assert.Equal(
            expected == CaseFilingReplayEvent.Exhausted
                ? $"intake-replay-exhausted:{candidate.ReceiptId:N}:{candidate.CaseId:N}:{candidate.AssociationVersion}"
                : $"intake-replay-failed:{candidate.ReceiptId:N}:{candidate.CaseId:N}:{candidate.AssociationVersion}:{priorFailures + 1}",
            record.OperationKey);
        Assert.True(record.OperationKey.Length <= 100);
        Assert.Equal(new ReplayCaseFilingsResult(1, 0, 1, expected == CaseFilingReplayEvent.Exhausted ? 1 : 0), result);
    }

    [Fact]
    public void TheBoundIsTheLivePathsAttemptsAndTheWindowIsTheExistingTwoHours()
    {
        Assert.Equal(5, ReplayCaseFilings.MaximumAttempts);
        Assert.Equal(TimeSpan.FromHours(2), IntakeEscapeWindow.Length);
    }

    [Theory]
    [InlineData("after-1-early", 1, 29, false)]
    [InlineData("after-1-due", 1, 30, true)]
    [InlineData("after-2-early", 2, 119, false)]
    [InlineData("after-2-due", 2, 120, true)]
    [InlineData("after-4-early", 4, 1799, false)]
    [InlineData("after-4-due", 4, 1800, true)]
    public void AFailedCandidateIsDueOnlyAfterTheLivePathsDelay(
        string row,
        int failedAttempts,
        int secondsSinceLastFailure,
        bool due)
    {
        Assert.NotEmpty(row);
        var candidate = Candidate(failedAttempts, Now.AddSeconds(-secondsSinceLastFailure));

        Assert.Equal(due, ReplayCaseFilings.IsDue(candidate, Now));
    }

    [Theory]
    [InlineData("pending-set", 2, 2, 1, false)]
    [InlineData("partial-set", 2, 1, 1, true)]
    [InlineData("failed-or-confirmed-set", 2, 2, 0, true)]
    [InlineData("no-plan", 0, 0, 0, true)]
    public void ASetWhosePlannedFilesAreAllRecordedWithOnePendingIsLeftToCustodyReconciliation(
        string row,
        int planned,
        int recorded,
        int pending,
        bool due)
    {
        Assert.NotEmpty(row);
        var candidate = Candidate(0, null) with
        {
            PlannedOccurrences = planned,
            RecordedOccurrences = recorded,
            PendingOccurrences = pending
        };

        Assert.Equal(due, ReplayCaseFilings.IsDue(candidate, Now));
    }

    [Fact]
    public async Task TheStoreIsAskedForTheTwoHourCutoffFromTheStoresClock()
    {
        var harness = new Harness();
        harness.Add();

        await harness.Sweep.ExecuteAsync(5);

        var page = Assert.Single(harness.Store.Pages);
        Assert.Null(page.After);
        Assert.Equal(Now.AddHours(-2), page.Cutoff);
        Assert.Equal(5, page.MaximumItems);
    }

    [Fact]
    public async Task TheCutoffFollowsTheStoresClockNotTheProcessClock()
    {
        var storeNow = Now.AddMinutes(7);
        var harness = new Harness(storeNow);
        harness.Add();

        await harness.Sweep.ExecuteAsync(5);

        Assert.Equal(storeNow.AddHours(-2), Assert.Single(harness.Store.Pages).Cutoff);
    }

    [Fact]
    public void ARelinkToTheSameCaseKeysItsAttemptsAfresh()
    {
        var first = Candidate(0, null);
        var relinked = first with { AssociationVersion = first.AssociationVersion + 2 };

        Assert.NotEqual(
            new CaseFilingReplayRecord(first, CaseFilingReplayEvent.Failed, 1, "x", Now).OperationKey,
            new CaseFilingReplayRecord(relinked, CaseFilingReplayEvent.Failed, 1, "x", Now).OperationKey);
        Assert.NotEqual(
            new CaseFilingReplayRecord(first, CaseFilingReplayEvent.Exhausted, 1, "x", Now).OperationKey,
            new CaseFilingReplayRecord(relinked, CaseFilingReplayEvent.Exhausted, 1, "x", Now).OperationKey);
    }

    [Fact]
    public async Task ANotDuePageIsPassedOverFromItsCursorUntilTheLimitIsDue()
    {
        var harness = new Harness();
        var early = harness.Add(failedAttempts: 1, lastFailedAtUtc: Now.AddSeconds(-1));
        var second = harness.Add(failedAttempts: 1, lastFailedAtUtc: Now.AddSeconds(-1));
        var due = harness.Add();

        var result = await harness.Sweep.ExecuteAsync(2);

        Assert.Equal(2, harness.Store.Pages.Count);
        Assert.Equal(new CaseFilingReplayCursor(second.LinkedAtUtc, second.ReceiptId), harness.Store.Pages[1].After);
        Assert.Equal([due.ReceiptId], harness.Promotion.Prepared);
        Assert.DoesNotContain(early.ReceiptId, harness.Promotion.Prepared);
        Assert.Equal(1, result.Candidates);
        Assert.Empty(harness.Store.Records);
    }

    /// <summary>
    /// A filer answer that nothing is left to file filed nothing, so the
    /// result does not count it as filed.
    /// </summary>
    [Fact]
    public async Task NothingLeftToFileIsNotCountedAsFiled()
    {
        var harness = new Harness();
        harness.Add();

        var result = await harness.Sweep.ExecuteAsync(5);

        Assert.Single(harness.Promotion.Prepared);
        Assert.Equal(new ReplayCaseFilingsResult(1, 0, 0, 0), result);
        Assert.Empty(harness.Store.Records);
    }

    /// <summary>
    /// A file removed from the Case is nothing left to file (operator,
    /// 31 December 2026, #3145). The filer leaves out a file its plan names
    /// as removed without handing it to custody, and one custody refuses as
    /// removed since the plan was read; the replay records no failure for
    /// either.
    /// </summary>
    [Theory]
    [InlineData("named-by-the-plan")]
    [InlineData("refused-by-custody")]
    public async Task AFileRemovedFromTheCaseIsLeftOutWithoutAFailure(string scenario)
    {
        var harness = new Harness();
        harness.Add();
        harness.Promotion.Disposition = AutomaticCaseEvidencePromotionPreparationDisposition.Ready;
        var named = scenario == "named-by-the-plan";
        harness.Promotion.NamesEveryFileRemoved = named;
        harness.Custody.RefusesAsRemoved = !named;

        var result = await harness.Sweep.ExecuteAsync(5);

        Assert.Equal(named ? 0 : 1, harness.Custody.Calls);
        Assert.Equal(0, result.Failures);
        Assert.Equal(0, result.Exhausted);
        Assert.Empty(harness.Store.Records);
        Assert.Empty(harness.Store.FileFailures);
        Assert.Empty(harness.Events);
        if (named)
        {
            Assert.Equal(new ReplayCaseFilingsResult(1, 0, 0, 0), result);
        }
    }

    [Fact]
    public async Task AReceiptRelinkedSinceThePageIsNotAttempted()
    {
        var harness = new Harness();
        var candidate = harness.Add();
        harness.Receipts.Linked[candidate.ReceiptId] = Guid.NewGuid();

        var result = await harness.Sweep.ExecuteAsync(5);

        Assert.Empty(harness.Promotion.Prepared);
        Assert.Empty(harness.Store.Records);
        Assert.Equal(new ReplayCaseFilingsResult(1, 0, 0, 0), result);
    }

    /// <summary>
    /// Every failed attempt writes one diagnostic, with its attempt and every
    /// cause it had, before its failure history; the attempt is settled
    /// exactly as before. A fault the sweep does not settle is logged once and
    /// still ends the sweep; a cancelled sweep and a filed attempt log
    /// nothing (#2656).
    /// </summary>
    [Theory]
    [InlineData("transient-first")]
    [InlineData("transient-fifth")]
    [InlineData("nontransient")]
    [InlineData("multi-file")]
    [InlineData("stored-failed")]
    [InlineData("unexpected")]
    [InlineData("cancelled")]
    [InlineData("filed")]
    public async Task FailedAttemptLogsItsCauseOnce(string scenario)
    {
        if (scenario is "unexpected" or "cancelled" or "filed")
        {
            await AssertUnsettledAttemptAsync(scenario);
            return;
        }

        var harness = new Harness();
        var fifth = scenario == "transient-fifth";
        var candidate = harness.Add(
            failedAttempts: fifth ? 4 : 0,
            lastFailedAtUtc: fifth ? Now.AddHours(-3) : null,
            terminalFailure: scenario == "multi-file");
        Exception? thrown = null;
        switch (scenario)
        {
            case "transient-first" or "transient-fifth":
                thrown = new TimeoutException("The filing connection timed out.");
                break;
            case "nontransient":
                thrown = new InvalidDataException("The automatic Case evidence plan is invalid.");
                break;
            case "multi-file":
                // Both planned files are missing from the retained store.
                harness.Promotion.Disposition = AutomaticCaseEvidencePromotionPreparationDisposition.Ready;
                harness.Receipts.ExtraAssets.Add(Attachment());
                harness.Artifacts.Missing.Add(SourceKey(candidate.ReceiptId));
                harness.Artifacts.Missing.Add(AttachmentKey);
                break;
            default:
                // Custody answers a stored failed state; no exception is raised.
                harness.Promotion.Disposition = AutomaticCaseEvidencePromotionPreparationDisposition.Ready;
                harness.Custody.Disposition = CaseArtifactCustodyDisposition.Failed;
                break;
        }
        harness.Promotion.Fault = thrown;

        await harness.Sweep.ExecuteAsync(5);

        var record = Assert.Single(harness.Store.Records);
        var logged = Assert.Single(harness.FailureLog.Entries);
        Assert.Equal("log", harness.Events[0]);
        Assert.Equal("record", harness.Events[^1]);
        Assert.Equal(candidate.ReceiptId, logged.ReceiptId);
        Assert.Equal(candidate.CaseId, logged.CaseId);
        Assert.Equal(candidate.AssociationVersion, logged.AssociationVersion);
        Assert.Equal(record.Attempt, logged.Attempt);
        Assert.Equal(ReplayCaseFilings.MaximumAttempts, logged.MaxAttempts);
        Assert.Equal(record.FailureCode, logged.FailureCode);
        Assert.Equal(record.Kind == CaseFilingReplayEvent.Exhausted, logged.Terminal);
        switch (scenario)
        {
            case "transient-first":
                Assert.Equal((CaseFilingReplayEvent.Failed, 1, "intake_processing_failure"),
                    (record.Kind, record.Attempt, record.FailureCode));
                Assert.Same(thrown, Assert.Single(logged.Causes).Exception);
                break;
            case "transient-fifth":
                Assert.Equal((CaseFilingReplayEvent.Exhausted, 5, "intake_processing_failure"),
                    (record.Kind, record.Attempt, record.FailureCode));
                Assert.Same(thrown, Assert.Single(logged.Causes).Exception);
                break;
            case "nontransient":
                Assert.Equal((CaseFilingReplayEvent.Exhausted, 1, "invalid_intake_data"),
                    (record.Kind, record.Attempt, record.FailureCode));
                Assert.Same(thrown, Assert.Single(logged.Causes).Exception);
                break;
            case "multi-file":
                Assert.Equal((CaseFilingReplayEvent.Failed, 1, "artifact_read_failure"),
                    (record.Kind, record.Attempt, record.FailureCode));
                Assert.Equal(2, logged.Causes.Count);
                Assert.Equal(
                    harness.Store.FileFailures.Select(item => item.AssetId).Order(),
                    logged.Causes.Select(cause => cause.AssetId!.Value).Order());
                Assert.All(logged.Causes, cause =>
                {
                    Assert.Equal("artifact_read_failure", cause.FailureCode);
                    var missing = Assert.IsType<FileNotFoundException>(cause.Exception);
                    Assert.Contains(cause.AssetId!.Value.ToString("D"), missing.Message, StringComparison.Ordinal);
                });
                // The diagnostic comes before each file's own failure row.
                Assert.Equal(MultiFileOrder, harness.Events);
                break;
            default:
                Assert.Equal((CaseFilingReplayEvent.Exhausted, 1, "case_custody_failed"),
                    (record.Kind, record.Attempt, record.FailureCode));
                var stored = Assert.Single(logged.Causes);
                Assert.Equal("case_custody_failed", stored.FailureCode);
                Assert.Null(stored.Exception);
                Assert.Null(stored.AssetId);
                break;
        }
    }

    private static async Task AssertUnsettledAttemptAsync(string scenario)
    {
        var harness = new Harness();
        var candidate = harness.Add();
        using var cancellation = new CancellationTokenSource();
        var unexpected = new OperationCanceledException("The filing was stopped by its own host.");
        switch (scenario)
        {
            case "unexpected":
                harness.Promotion.Fault = unexpected;
                break;
            case "cancelled":
                harness.Promotion.Cancel = cancellation;
                break;
            default:
                harness.Promotion.Disposition = AutomaticCaseEvidencePromotionPreparationDisposition.Ready;
                break;
        }

        if (scenario == "filed")
        {
            Assert.Equal(new ReplayCaseFilingsResult(1, 1, 0, 0), await harness.Sweep.ExecuteAsync(5, cancellation.Token));
            Assert.Empty(harness.FailureLog.Entries);
        }
        else if (scenario == "cancelled")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => harness.Sweep.ExecuteAsync(5, cancellation.Token));
            Assert.Empty(harness.FailureLog.Entries);
        }
        else
        {
            Assert.Same(unexpected, await Assert.ThrowsAsync<OperationCanceledException>(
                () => harness.Sweep.ExecuteAsync(5, cancellation.Token)));
            var logged = Assert.Single(harness.FailureLog.Entries);
            Assert.Equal((candidate.ReceiptId, candidate.CaseId, 1, true, "unexpected_intake_processing_failure"),
                (logged.ReceiptId, logged.CaseId, logged.Attempt, logged.Terminal, logged.FailureCode));
            Assert.Same(unexpected, Assert.Single(logged.Causes).Exception);
        }
        Assert.Empty(harness.Store.Records);
    }

    [Fact]
    public async Task ALogThatCannotBeWrittenStillRecordsTheAttempt()
    {
        var harness = new Harness();
        harness.Add();
        harness.FailureLog.Throws = true;
        harness.Promotion.Fault = new TimeoutException("The filing connection timed out.");

        var result = await harness.Sweep.ExecuteAsync(5);

        Assert.Equal(CaseFilingReplayEvent.Failed, Assert.Single(harness.Store.Records).Kind);
        Assert.Equal(new ReplayCaseFilingsResult(1, 0, 1, 0), result);
    }

    private const string AttachmentKey = "retained/attachment";

    /// <summary>One diagnostic, then each file's failure row, then the attempt's.</summary>
    private static readonly string[] MultiFileOrder = ["log", "file", "file", "record"];

    private static string SourceKey(Guid receiptId) => $"retained/{receiptId:N}";

    private static IntakeAssetRecord Attachment() => new(
        Guid.NewGuid(),
        "attachment 1",
        "estimate.pdf",
        "application/pdf",
        IntakeAssetKind.Attachment,
        IntakeAssetDisposition.Attachment,
        Content.Length,
        ContentHash,
        AttachmentKey,
        null,
        null,
        null,
        null);

    private static CaseFilingReplayCandidate Candidate(int failedAttempts, DateTimeOffset? lastFailedAtUtc) =>
        new(Guid.NewGuid(), Guid.NewGuid(), Now.AddMinutes(-30), 1, 3, failedAttempts, lastFailedAtUtc, 0, 0, 0);

    private sealed class Harness
    {
        public Harness(DateTimeOffset? storeNow = null)
        {
            Store = new FakeReplayStore(Events);
            FailureLog = new RecordingFailureLog(Events);
            Sweep = new ReplayCaseFilings(
                Store,
                Receipts,
                new PromoteAssociatedIntakeCaseEvidence(Artifacts, Custody, Promotion),
                new FixedTimeProvider(Now),
                new FixedStoreClock(storeNow ?? Now),
                FailureLog);
        }

        /// <summary>What the log and the store were asked to write, in order.</summary>
        public List<string> Events { get; } = [];
        public FakeReplayStore Store { get; }
        public FakeReceipts Receipts { get; } = new();
        public FakePromotionStore Promotion { get; } = new();
        public FakeArtifacts Artifacts { get; } = new();
        public FakeCustody Custody { get; } = new();
        public RecordingFailureLog FailureLog { get; }
        public ReplayCaseFilings Sweep { get; }

        public CaseFilingReplayCandidate Add(
            int failedAttempts = 0,
            DateTimeOffset? lastFailedAtUtc = null,
            bool terminalFailure = false)
        {
            var candidate = Candidate(failedAttempts, lastFailedAtUtc) with
            {
                LinkedAtUtc = Now.AddMinutes(-30).AddSeconds(Store.Candidates.Count),
                TerminalFailure = terminalFailure
            };
            Store.Candidates.Add(candidate);
            Receipts.Linked[candidate.ReceiptId] = candidate.CaseId;
            return candidate;
        }
    }

    private sealed record ListedPage(
        CaseFilingReplayCursor? After,
        DateTimeOffset Cutoff,
        int MaximumItems);

    private sealed class FakeReplayStore(List<string> events) : ICaseFilingReplayStore
    {
        public Task ResolveFailedImageMovesAsync(DateTimeOffset now, int maximumItems, Action<Guid, Exception> onFailure,
            CancellationToken cancellationToken) => throw new InvalidOperationException("Receipt replay must not read Box folders.");

        public Task ReleaseExpiredImagesAsync(DateTimeOffset cutoff, DateTimeOffset now, int maximumItems,
            CancellationToken cancellationToken) => Task.CompletedTask;

        public List<CaseFilingReplayCandidate> Candidates { get; } = [];
        public List<ListedPage> Pages { get; } = [];
        public List<CaseFilingReplayRecord> Records { get; } = [];
        public List<(Guid AssetId, string FailureCode)> FileFailures { get; } = [];

        public Task<IReadOnlyList<CaseFilingReplayCandidate>> ListFailedForStagedReceiptAsync(
            Guid stagedReceiptId, DateTimeOffset systemAssociationCutoff, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CaseFilingReplayCandidate>>([]);

        public Task<IReadOnlyList<CaseFilingReplayCandidate>> ListDueAsync(
            CaseFilingReplayCursor? after,
            DateTimeOffset systemAssociationCutoff,
            int maximumItems,
            CancellationToken cancellationToken)
        {
            Pages.Add(new(after, systemAssociationCutoff, maximumItems));
            IReadOnlyList<CaseFilingReplayCandidate> page = Candidates
                .OrderBy(candidate => candidate.LinkedAtUtc)
                .ThenBy(candidate => candidate.ReceiptId)
                .Where(candidate => after is null
                    || candidate.LinkedAtUtc > after.LinkedAtUtc
                    || (candidate.LinkedAtUtc == after.LinkedAtUtc
                        && candidate.ReceiptId.CompareTo(after.ReceiptId) > 0))
                .Take(maximumItems)
                .ToArray();
            return Task.FromResult(page);
        }

        public Task RecordAsync(CaseFilingReplayRecord entry, CancellationToken cancellationToken)
        {
            events.Add("record");
            Records.Add(entry);
            return Task.CompletedTask;
        }

        public Task RecordFileFailureAsync(CaseFilingReplayCandidate candidate, Guid assetId,
            string failureCode, DateTimeOffset occurredAtUtc, CancellationToken cancellationToken)
        {
            events.Add("file");
            FileFailures.Add((assetId, failureCode));
            return Task.CompletedTask;
        }
    }

    private sealed class FakeReceipts : IIntakeReceiptQueries
    {
        public Dictionary<Guid, Guid> Linked { get; } = [];

        /// <summary>Retained files every receipt carries beside its source.</summary>
        public List<IntakeAssetRecord> ExtraAssets { get; } = [];

        public Task<IntakeReceipt?> GetAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult<IntakeReceipt?>(Linked.TryGetValue(id, out var caseId) ? Receipt(id, caseId) : null);

        private IntakeReceipt Receipt(Guid id, Guid caseId) => new(
            id,
            "follow-up.eml",
            "message/rfc822",
            Content.Length,
            ContentHash,
            new IntakeSourceIdentity(IntakeSourceChannel.Mailbox, id.ToString("N")),
            Now,
            Now,
            IntakeDecision.NeedsSorting,
            "test",
            [],
            [],
            null,
            [],
            null,
            null,
            false,
            "test",
            "1",
            null,
            null,
            Assets:
            [
                new IntakeAssetRecord(
                    Guid.NewGuid(),
                    "source",
                    "follow-up.eml",
                    "message/rfc822",
                    IntakeAssetKind.Source,
                    IntakeAssetDisposition.Source,
                    Content.Length,
                    ContentHash,
                    SourceKey(id),
                    null,
                    null,
                    null,
                    null),
                .. ExtraAssets
            ],
            ManualLinkedCaseId: caseId,
            ManualAssociationVersion: 1,
            ManualAssociationActorKind: ActorKind.SystemWorker);
    }

    /// <summary>
    /// The filer's plan step: it answers or throws as the test sets, so the
    /// filer never reaches content or custody.
    /// </summary>
    private sealed class FakePromotionStore : IAutomaticCaseEvidencePromotionStore
    {
        public Exception? Fault { get; set; }
        public AutomaticCaseEvidencePromotionPreparationDisposition Disposition { get; set; } =
            AutomaticCaseEvidencePromotionPreparationDisposition.NotApplicable;
        public List<Guid> Prepared { get; } = [];

        /// <summary>When set, the plan names every file as removed from the Case.</summary>
        public bool NamesEveryFileRemoved { get; set; }

        /// <summary>When set, the sweep is cancelled while the plan is asked for.</summary>
        public CancellationTokenSource? Cancel { get; set; }

        public Task<AutomaticCaseEvidencePromotionPreparation> PrepareAsync(
            AutomaticCaseEvidencePromotionRequest request,
            CancellationToken cancellationToken)
        {
            Prepared.Add(request.IntakeReceiptId);
            if (Cancel is { } cancel)
            {
                cancel.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }
            return Fault is { } fault
                ? Task.FromException<AutomaticCaseEvidencePromotionPreparation>(fault)
                : Task.FromResult(new AutomaticCaseEvidencePromotionPreparation(
                    Disposition, request.CaseId, 3,
                    RemovedAssetIds: NamesEveryFileRemoved ? request.AssetIds : null));
        }
    }

    /// <summary>The retained store: every file holds <see cref="Content"/> unless it is missing.</summary>
    private sealed class FakeArtifacts : IIntakeArtifactStore
    {
        public HashSet<string> Missing { get; } = [];

        public Task<string> StoreAsync(string contentHash, ReadOnlyMemory<byte> content, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<StagedArtifactInventoryItem> StageAsync(
            Guid stagedReceiptId, string contentHash, Stream content, long contentLength,
            DateTimeOffset firstSeenAtUtc, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ReadOnlyMemory<byte>?> ReadByHashAsync(string contentHash, CancellationToken cancellationToken) =>
            Task.FromResult<ReadOnlyMemory<byte>?>(null);

        public Task<ReadOnlyMemory<byte>?> ReadAsync(string storageKey, CancellationToken cancellationToken) =>
            // A missing file reads as no content, not as an empty one: a null
            // byte[] would convert to an empty memory and fail as corrupt.
            Task.FromResult(Missing.Contains(storageKey) ? (ReadOnlyMemory<byte>?)null : Content);
    }

    /// <summary>
    /// Case custody that answers every file with one disposition, or refuses
    /// every file as removed from the Case.
    /// </summary>
    private sealed class FakeCustody : ICaseArtifactCustody
    {
        public CaseArtifactCustodyDisposition Disposition { get; set; } = CaseArtifactCustodyDisposition.Pending;
        public bool RefusesAsRemoved { get; set; }
        public int Calls { get; private set; }

        public Task<CaseArtifactCustodyResult> RetainAsync(
            CaseArtifactCustodyRequest request,
            CancellationToken cancellationToken)
        {
            Calls++;
            return RefusesAsRemoved
                ? Task.FromException<CaseArtifactCustodyResult>(new CaseArtifactRemovedException())
                : Task.FromResult(new CaseArtifactCustodyResult(
                    Disposition, null, null, null, null, null, null, null, null,
                    Disposition == CaseArtifactCustodyDisposition.Failed ? "case_custody_failed" : null, null));
        }
    }

    private sealed record LoggedCaseFiling(
        Guid ReceiptId,
        Guid CaseId,
        long AssociationVersion,
        int Attempt,
        int MaxAttempts,
        string FailureCode,
        bool Terminal,
        IReadOnlyList<CaseFilingFailureCause> Causes);

    private sealed class RecordingFailureLog(List<string> events) : IIntakeProcessingFailureLog
    {
        public List<LoggedCaseFiling> Entries { get; } = [];

        public bool Throws { get; set; }

        public void TransientFailure(
            Guid stagedReceiptId,
            Guid workItemId,
            Guid? processedReceiptId,
            int attemptCount,
            int maxAttempts,
            string failureCode,
            bool terminal,
            Exception exception) =>
            throw new InvalidOperationException("The replay sweep logs no queued-processing failure.");

        public void CaseFilingFailure(
            Guid receiptId,
            Guid caseId,
            long associationVersion,
            int attempt,
            int maxAttempts,
            string failureCode,
            bool terminal,
            IReadOnlyList<CaseFilingFailureCause> causes)
        {
            if (Throws)
            {
                throw new InvalidOperationException("Logger provider failed.");
            }
            events.Add("log");
            Entries.Add(new(receiptId, caseId, associationVersion, attempt, maxAttempts, failureCode, terminal, causes));
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
