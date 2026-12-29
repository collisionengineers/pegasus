using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Vehicle;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

public sealed partial class AssessmentPersistenceIntegrationTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("WVWZZZ1JZXW000001")]
    public async Task AFailureCheckingTheVinDoesNotHoldBackTheValuation(string? vin)
    {
        var logger = new DiagnosticLogCapture<EfGlassVinFill>();
        var fill = new EfGlassVinFill(new UnavailableVinContextFactory(), TimeProvider.System, logger);
        var actor = AutomaticRequestPolicy.Actor(AutomaticRequestKind.GlassesValuation);

        var mayContinue = await fill.FillAsync(actor, Guid.NewGuid(), CaseWorkSelector.Current,
            vin, "AB12CDE", CancellationToken.None);

        Assert.True(mayContinue);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("InvalidOperationException", entry.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ValuationSource.Glasses, true)]
    [InlineData(ValuationSource.Glasses, false)]
    [InlineData(ValuationSource.Cazana, true)]
    [InlineData(ValuationSource.Cazana, false)]
    [InlineData(ValuationSource.Brego, true)]
    [InlineData(ValuationSource.Brego, false)]
    [InlineData(ValuationSource.Cap, true)]
    [InlineData(ValuationSource.Cap, false)]
    public async Task AGuideAnswerOnlyWritesToItsRequestedVehicle(ValuationSource source, bool changeRegistration)
    {
        await using var harness = await Harness.CreateAsync(shared);
        var accepted = await harness.AcceptAsync($"late-guide-{source}-{changeRegistration}");
        var caseId = accepted.Identity.CaseId;
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            context.CaseDataFields.Add(new CaseDataFieldEntity
            {
                WorkId = caseId,
                FieldName = CaseDataFieldNames.VehicleMileage,
                ValueKind = CaseDataCodes.Confirmed,
                ValueType = CaseDataCodes.Integer,
                Value = "42000",
                SourceKind = CaseDataCodes.StaffCorrection,
                SourceIdentity = "test",
                SourceLabel = "Fixture",
                PolicyKey = CaseDataPolicy.EditPolicyKey,
                PolicyVersion = CaseDataPolicy.EditPolicyVersion,
                ConfirmedByActor = "test",
                ConfirmedAtUtc = StartUtc
            });
            await context.SaveChangesAsync();
        }
        var provider = new PausedGuide(source);
        var ledger = new EfGuideValuationFetchLedger(harness.Factory);
        var reports = new RecordedGuideReports();
        var fill = new EfGlassVinFill(harness.Factory, harness.Clock, NullLogger<EfGlassVinFill>.Instance);
        var fetch = new FetchGuideValuation([provider], new EfCaseDataStore(harness.Factory), reports, fill, ledger, harness.Clock);
        var actor = AutomaticRequestPolicy.Actor(source switch
        {
            ValuationSource.Glasses => AutomaticRequestKind.GlassesValuation,
            ValuationSource.Cazana => AutomaticRequestKind.CazanaValuation,
            ValuationSource.Brego => AutomaticRequestKind.BregoValuation,
            _ => AutomaticRequestKind.CapValuation
        });
        var pending = fetch.ExecuteAsync(new(caseId, 0, actor, $"late-fetch-{source}-{changeRegistration}", "", source,
            new DateOnly(2031, 5, 1)), CancellationToken.None);
        await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("AB12CDE", string.Concat(provider.Registration!.Where(character => !char.IsWhiteSpace(character))).ToUpperInvariant());
        if (changeRegistration)
        {
            var lease = await harness.AcquireLeaseAsync(caseId, 0, harness.EngineerActor, $"late-reg-lease-{source}");
            await new EfCaseWorkspaceStore(harness.Factory, harness.Clock).SaveAsync(
                new SaveCaseWorkspaceRequest(caseId, lease.Version, harness.EngineerActor, $"late-reg-save-{source}", null, lease.Token)
                {
                    Vehicle = new("CD34EFG", null, null, null, new Dictionary<string, string?>(StringComparer.Ordinal)),
                    ClearVehicleData = true
                }, CancellationToken.None);
        }
        provider.Release.SetResult(true);
        if (changeRegistration)
            await Assert.ThrowsAsync<StaleVehicleAnswerException>(() => pending);
        else
            Assert.NotNull(await pending);

        var answer = await ledger.FindLatestAnswerByActorAsync(caseId, source, actor, CancellationToken.None);
        Assert.NotNull(answer);
        Assert.Equal("AB12CDE", answer.Registration);
        Assert.Single(reports.Requests);
        Assert.Equal("AB12CDE", string.Concat(reports.Requests[0].Registration.Where(character => !char.IsWhiteSpace(character))).ToUpperInvariant());
        var card = new ValuationDetails(source, new DateOnly(2031, 5, 6), new TimeOnly(11, 30), null,
            17_000m, 16_000m, new DateOnly(2031, 5, 1), answer.Id);
        var recorded = await new EfAutomaticRequestStore(harness.Factory).RecordAutomaticAsync(
            caseId, caseId, actor, $"late-card-{source}-{changeRegistration}", card,
            harness.Clock.GetUtcNow(), null, CancellationToken.None);
        Assert.Equal(!changeRegistration, recorded);
        await using var read = await harness.Factory.CreateDbContextAsync();
        Assert.Equal(changeRegistration ? 0 : 1, await read.CaseValuations.CountAsync(item => item.WorkId == caseId));
        var vin = await read.CaseAssessmentFields.AsNoTracking()
            .Where(item => item.WorkId == caseId && item.FieldPath == AssessmentVocabulary.VehicleVin)
            .Select(item => item.Value).SingleOrDefaultAsync();
        Assert.Equal(!changeRegistration && source != ValuationSource.Cap ? PausedGuide.Vin : null, vin);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnExperianAnswerOnlyWritesToItsRequestedVehicle(bool changeRegistration)
    {
        await using var harness = await Harness.CreateAsync(shared);
        var accepted = await harness.AcceptAsync($"late-history-{changeRegistration}");
        var caseId = accepted.Identity.CaseId;
        var actor = harness.AutomationActor;
        var lease = await harness.AcquireLeaseAsync(caseId, 0, actor, $"late-history-lease-{changeRegistration}");
        var provider = new PausedHistory();
        var check = new RunVehicleHistoryCheck(
            [provider], new EfCaseDataStore(harness.Factory), harness.SaveAssessment,
            new EfVehicleHistoryCheckAnswers(harness.Factory, harness.Clock));
        var pending = check.ExecuteAsync(new(caseId, lease.Version, actor, $"late-history-check-{changeRegistration}",
            lease.Token, "AB12CDE"), CancellationToken.None);
        await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        if (changeRegistration)
        {
            await using var context = await harness.Factory.CreateDbContextAsync();
            await using var transaction = await context.Database.BeginReadCommittedAsync(CancellationToken.None);
            await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, caseId, CancellationToken.None);
            var fields = await context.CaseDataFields.Where(field => field.WorkId == caseId
                && field.FieldName == CaseDataFieldNames.VehicleRegistration
                && (field.ValueKind == CaseDataCodes.Fact || field.ValueKind == CaseDataCodes.Confirmed)).ToArrayAsync();
            Assert.NotEmpty(fields);
            foreach (var field in fields) field.Value = "CD34EFG";
            var workflow = await context.CaseWorkflows.SingleAsync(item => item.CaseId == caseId);
            CaseMutationGuard.Advance(workflow);
            await context.SaveChangesAsync();
            await transaction.CommitAsync();
        }
        provider.Release.SetResult(true);
        if (changeRegistration)
            await Assert.ThrowsAsync<StaleVehicleAnswerException>(() => pending);
        else
            Assert.Equal(VehicleHistoryCheckOutcome.Recorded, await pending);

        await using var read = await harness.Factory.CreateDbContextAsync();
        Assert.Equal(changeRegistration ? 0 : 1, await read.CaseAssessmentFields.CountAsync(item =>
            item.WorkId == caseId && item.FieldPath == AssessmentVocabulary.HistoryCheck));
    }

    [Fact]
    public async Task AnExperianAnswerWhoseSaveIsRefusedAsStaleIsKeptAndNotBoughtAgain()
    {
        await using var harness = await Harness.CreateAsync(shared);
        var accepted = await harness.AcceptAsync("kept-history");
        var caseId = accepted.Identity.CaseId;
        var actor = harness.AutomationActor;
        var lease = await harness.AcquireLeaseAsync(caseId, 0, actor, "kept-history-lease");
        var answer = VehicleHistoryCheckResult.Found(
            [new("CAT S", "NOT STOLEN", new DateOnly(2020, 2, 1))],
            plateChangeOnRecord: true,
            importedFromOutsideEu: new(2015, 2010));
        var provider = new CountingHistory(answer);
        var answers = new EfVehicleHistoryCheckAnswers(harness.Factory, harness.Clock);
        var check = new RunVehicleHistoryCheck(
            [provider], new EfCaseDataStore(harness.Factory), harness.SaveAssessment, answers);

        await Assert.ThrowsAsync<CaseVersionConflictException>(() => check.ExecuteAsync(
            new(caseId, lease.Version + 1, actor, "kept-history-stale", lease.Token, "AB12CDE"),
            CancellationToken.None));

        Assert.NotNull(await answers.FindAsync(caseId, "AB12CDE", long.MaxValue, CancellationToken.None));
        Assert.Null(await answers.FindAsync(caseId, "CD34EFG", long.MaxValue, CancellationToken.None));

        var outcome = await check.ExecuteAsync(
            new(caseId, lease.Version, actor, "kept-history-again", lease.Token, "AB12CDE"),
            CancellationToken.None);

        Assert.Equal(VehicleHistoryCheckOutcome.Recorded, outcome);
        Assert.Equal(1, provider.Calls);
        // The save that records the answer leaves none waiting.
        Assert.Null(await answers.FindAsync(caseId, "AB12CDE", long.MaxValue, CancellationToken.None));
        await using var read = await harness.Factory.CreateDbContextAsync();
        var recorded = await read.CaseAssessmentFields.AsNoTracking().SingleAsync(item =>
            item.WorkId == caseId && item.FieldPath == AssessmentVocabulary.HistoryCheck);
        Assert.Equal(VehicleHistoryCheckNarrative.Compose(answer), recorded.Value);
    }

    [Fact]
    public async Task ARepeatOfARecordedExperianCheckAsksNothingAndLeavesAWaitingAnswer()
    {
        await using var harness = await Harness.CreateAsync(shared);
        var accepted = await harness.AcceptAsync("repeated-history");
        var caseId = accepted.Identity.CaseId;
        var actor = harness.AutomationActor;
        var lease = await harness.AcquireLeaseAsync(caseId, 0, actor, "repeated-history-lease");
        var provider = new CountingHistory(VehicleHistoryCheckResult.Found([]));
        var answers = new EfVehicleHistoryCheckAnswers(harness.Factory, harness.Clock);
        var check = new RunVehicleHistoryCheck(
            [provider], new EfCaseDataStore(harness.Factory), harness.SaveAssessment, answers);
        var request = new RunVehicleHistoryCheckRequest(
            caseId, lease.Version, actor, "repeated-history-check", lease.Token, "AB12CDE");

        await check.ExecuteAsync(request, CancellationToken.None);
        var repeat = await check.ExecuteAsync(request, CancellationToken.None);

        Assert.Equal(VehicleHistoryCheckOutcome.Recorded, repeat);
        Assert.Equal(1, provider.Calls);
        Assert.Null(await answers.FindAsync(caseId, "AB12CDE", long.MaxValue, CancellationToken.None));
        // The same key over different inputs is a conflict, and asks nothing.
        await Assert.ThrowsAsync<CaseOperationConflictException>(() => check.ExecuteAsync(
            request with { ExpectedVersion = lease.Version + 1 }, CancellationToken.None));
        Assert.Equal(1, provider.Calls);
        // A new check begun after the record asks again, though the assistant
        // still presents the version it had before.
        await check.ExecuteAsync(
            request with { OperationKey = "repeated-history-later" }, CancellationToken.None);
        Assert.Equal(2, provider.Calls);

        // A later check refused as stale leaves its answer waiting; the repeat
        // still answers as recorded and does not consume it.
        await Assert.ThrowsAsync<CaseVersionConflictException>(() => check.ExecuteAsync(
            request with { ExpectedVersion = lease.Version + 5, OperationKey = "repeated-history-stale" },
            CancellationToken.None));
        Assert.Equal(VehicleHistoryCheckOutcome.Recorded, await check.ExecuteAsync(request, CancellationToken.None));
        Assert.Equal(3, provider.Calls);
        Assert.NotNull(await answers.FindAsync(caseId, "AB12CDE", long.MaxValue, CancellationToken.None));

        // A fresh check records the waiting answer; the one after that asks again.
        await check.ExecuteAsync(
            request with { ExpectedVersion = lease.Version + 2, OperationKey = "repeated-history-waiting" },
            CancellationToken.None);
        Assert.Equal(3, provider.Calls);
        await check.ExecuteAsync(
            request with { ExpectedVersion = lease.Version + 3, OperationKey = "repeated-history-fresh" },
            CancellationToken.None);
        Assert.Equal(4, provider.Calls);
    }

    /// <summary>
    /// Two checks of one Case and registration at once: the second waits until
    /// the first has saved, and, made before that save, uses its answer. So
    /// Experian is asked once.
    /// </summary>
    [Fact]
    public async Task OverlappingExperianChecksAskOnce()
    {
        await using var harness = await Harness.CreateAsync(shared);
        var accepted = await harness.AcceptAsync("overlapping-history");
        var caseId = accepted.Identity.CaseId;
        var actor = harness.AutomationActor;
        var lease = await harness.AcquireLeaseAsync(caseId, 0, actor, "overlapping-history-lease");
        var provider = new PausedHistory();
        var answers = new SignallingHistoryAnswers(
            new EfVehicleHistoryCheckAnswers(harness.Factory, harness.Clock));
        var check = new RunVehicleHistoryCheck(
            [provider], new EfCaseDataStore(harness.Factory), harness.SaveAssessment, answers);
        var request = new RunVehicleHistoryCheckRequest(
            caseId, lease.Version, actor, "overlapping-history-first", lease.Token, "AB12CDE");

        var first = check.ExecuteAsync(request, CancellationToken.None);
        Task<VehicleHistoryCheckOutcome> second;
        try
        {
            await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
            second = check.ExecuteAsync(
                request with { OperationKey = "overlapping-history-second" }, CancellationToken.None);
            // The second has read the Case and is now waiting for the first.
            await answers.SecondHold.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            provider.Release.TrySetResult(true);
        }

        Assert.Equal(VehicleHistoryCheckOutcome.Recorded, await first);
        Assert.Equal(VehicleHistoryCheckOutcome.Recorded, await second);
        Assert.Equal(1, provider.Calls);
        // The second recording it again did not make the answer newer.
        Assert.Null(await answers.FindAsync(caseId, "AB12CDE", lease.Version + 1, CancellationToken.None));
    }

    /// <summary>The real store, saying when a second check has reached the hold.</summary>
    private sealed class SignallingHistoryAnswers(IVehicleHistoryCheckAnswers inner) : IVehicleHistoryCheckAnswers
    {
        private int holds;

        public TaskCompletionSource<bool> SecondHold { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IAsyncDisposable> HoldAsync(
            Guid caseId, string registration, CancellationToken cancellationToken)
        {
            var holding = inner.HoldAsync(caseId, registration, cancellationToken);
            if (Interlocked.Increment(ref holds) == 2)
            {
                SecondHold.TrySetResult(true);
            }

            return holding;
        }

        public Task<VehicleHistoryCheckResult?> FindAsync(
            Guid caseId, string registration, long observedVersion, CancellationToken cancellationToken) =>
            inner.FindAsync(caseId, registration, observedVersion, cancellationToken);

        public Task<bool> IsRecordedAsync(SaveAssessmentRequest check, CancellationToken cancellationToken) =>
            inner.IsRecordedAsync(check, cancellationToken);

        public Task KeepAsync(
            Guid caseId, string registration, VehicleHistoryCheckResult answer, CancellationToken cancellationToken) =>
            inner.KeepAsync(caseId, registration, answer, cancellationToken);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task ACaseSaveChecksTheFetchedVehicleEvenWhenTheCardMonthChanges(bool rollover, bool changeRegistration)
    {
        await using var harness = await Harness.CreateAsync(shared);
        var fixtureKey = $"late-guide-same-save-{rollover}-{changeRegistration}";
        var accepted = await harness.AcceptAsync(fixtureKey);
        var caseId = accepted.Identity.CaseId;
        var actor = harness.EngineerActor;
        var now = harness.Clock.GetUtcNow();
        var ledger = new EfGuideValuationFetchLedger(harness.Factory);
        var month = new DateOnly(2031, 5, 1);
        var key = new GuideValuationFetchKey(caseId, ValuationSource.Cap, month, "AB12CDE", 42000, "miles");
        var claim = await ledger.TryClaimAsync(key, actor, now, now.AddMinutes(10), CancellationToken.None);
        Assert.NotNull(claim);
        var answerId = await ledger.MarkAnsweredAsync(key, claim, actor, 17000m, 16000m, month, now, CancellationToken.None);
        Assert.NotNull(answerId);
        var card = new ValuationDetails(ValuationSource.Cap, new DateOnly(2031, 5, 6), new TimeOnly(11, 30),
            null, 17000m, 16000m, rollover ? month.AddMonths(1) : month, answerId.Value);
        var lease = await harness.AcquireLeaseAsync(caseId, 0, actor, $"{fixtureKey}-lease");

        var save = new EfCaseWorkspaceStore(harness.Factory, harness.Clock);
        var request =
            new SaveCaseWorkspaceRequest(caseId, lease.Version, actor, $"{fixtureKey}-write", null, lease.Token)
            {
                Vehicle = changeRegistration ? new("CD34EFG", null, null, null, new Dictionary<string, string?>(StringComparer.Ordinal)) : null,
                ClearVehicleData = changeRegistration,
                Valuation = new([card], null)
            };
        // A confirmed change drops the card posted with it, which belongs to the
        // previous vehicle: the save is not refused, and no card is recorded.
        await save.SaveAsync(request, CancellationToken.None);

        var data = await new EfCaseDataStore(harness.Factory).GetAsync(caseId, CaseWorkSelector.Current, CancellationToken.None);
        var registration = (data!.Vehicle.Registration.Confirmed ?? data.Vehicle.Registration.Fact)?.Value;
        Assert.Equal(
            changeRegistration ? "CD34EFG" : "AB12CDE",
            string.Concat(registration!.Where(character => !char.IsWhiteSpace(character))).ToUpperInvariant());
        await using var read = await harness.Factory.CreateDbContextAsync();
        var cards = await read.CaseValuations.Where(item => item.WorkId == caseId).ToArrayAsync();
        if (changeRegistration)
            Assert.Empty(cards);
        else
            Assert.Null(Assert.Single(cards).PricedAtFetchId);
    }

    /// <summary>
    /// The registration is changed by mistake and changed back: the change
    /// blanked the card, and Get valuation fills it again from the paid answer
    /// without asking the provider again. So it does for an answer nobody saved
    /// and one whose card was typed over; the answer a card holds is not given.
    /// </summary>
    [Fact]
    public async Task ARegistrationChangedBackFillsTheCardFromThePaidAnswer()
    {
        await using var harness = await Harness.CreateAsync(shared);
        var accepted = await harness.AcceptAsync("changed-back-guide");
        var caseId = accepted.Identity.CaseId;
        var actor = harness.EngineerActor;
        var month = new DateOnly(2031, 5, 1);
        var ledger = new EfGuideValuationFetchLedger(harness.Factory);
        var key = new GuideValuationFetchKey(caseId, ValuationSource.Brego, month, "AB12CDE", 42000, "miles");
        var askedAt = harness.Clock.GetUtcNow();
        var claim = await ledger.TryClaimAsync(key, actor, askedAt, askedAt.AddMinutes(10), CancellationToken.None);
        Assert.NotNull(claim);
        var answerId = await ledger.MarkAnsweredAsync(
            key, claim, actor, 17000m, 16000m, month, askedAt, CancellationToken.None);
        Assert.NotNull(answerId);

        async Task<Guid?> UnheldAsync() => (await ledger.FindUnheldAnswerAsync(
            key, CaseWorkSelector.Current, harness.Clock.GetUtcNow(), CancellationToken.None))?.Id;

        // Nobody has saved the answer: it is given back.
        Assert.Equal(answerId, await UnheldAsync());

        var card = new ValuationDetails(ValuationSource.Brego, new DateOnly(2031, 5, 6), new TimeOnly(11, 30),
            null, 17000m, 16000m, month, answerId.Value);
        var store = new EfCaseWorkspaceStore(harness.Factory, harness.Clock);
        long version = 0;
        async Task SaveAsync(string name, string? registration, ValuationDetails? entry)
        {
            // A card saved at the instant of a change is the previous vehicle's.
            harness.Advance(TimeSpan.FromMinutes(1));
            var lease = await harness.AcquireLeaseAsync(caseId, version, actor, $"changed-back-{name}-lease");
            var saved = await store.SaveAsync(
                new SaveCaseWorkspaceRequest(caseId, lease.Version, actor, $"changed-back-{name}", null, lease.Token)
                {
                    Vehicle = registration is null
                        ? null
                        : new(registration, null, null, null, new Dictionary<string, string?>(StringComparer.Ordinal)),
                    ClearVehicleData = registration is not null,
                    Valuation = entry is null ? null : new([entry], null)
                },
                CancellationToken.None);
            version = saved.Version;
        }

        await SaveAsync("card", null, card);
        Assert.Null(await UnheldAsync());
        // Figures typed by hand over the card's: no card holds the answer.
        await SaveAsync("typed", null, card with { RetailValue = 17500m, PricedAtFetchId = null });
        Assert.Equal(answerId, await UnheldAsync());
        await SaveAsync("fetched-again", null, card);
        Assert.Null(await UnheldAsync());
        await SaveAsync("away", "CD34EFG", null);
        await SaveAsync("back", "AB12CDE", null);

        Assert.Null(await ledger.TryClaimAsync(
            key, actor, harness.Clock.GetUtcNow(), harness.Clock.GetUtcNow().AddMinutes(10), CancellationToken.None));
        var unheld = await ledger.FindUnheldAnswerAsync(
            key, CaseWorkSelector.Current, harness.Clock.GetUtcNow(), CancellationToken.None);
        Assert.NotNull(unheld);
        Assert.Equal(answerId, unheld.Id);
        Assert.Equal(17000m, unheld.RetailValue);
        Assert.Equal(16000m, unheld.TradeValue);

        await SaveAsync("again", null, card);

        Assert.Null(await UnheldAsync());
        await using var read = await harness.Factory.CreateDbContextAsync();
        var priced = await read.CaseValuations.AsNoTracking()
            .SingleAsync(item => item.WorkId == caseId && item.PricedAtFetchId == answerId);
        var listed = Assert.Single(
            await harness.Valuations.ListForCaseAsync(caseId, CaseWorkSelector.Current, CancellationToken.None),
            item => item.ValuationId == priced.Id);
        Assert.Equal(17000m, listed.Details.RetailValue);
        Assert.Equal(16000m, listed.Details.TradeValue);
    }

    private sealed class PausedGuide(ValuationSource source) : IGuideValuationProvider
    {
        public const string Vin = "WVWZZZ1JZXW000001";
        public ValuationSource Source => source;
        public string? Registration { get; private set; }
        public TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<GuideValuationQuote> GetAsync(GuideValuationRequest request, CancellationToken cancellationToken)
        {
            Registration = request.Registration;
            Started.TrySetResult(true);
            await Release.Task.WaitAsync(cancellationToken);
            return new(17_000m, 16_000m, request.GuideMonth, request.Mileage)
            {
                Vin = source == ValuationSource.Cap ? null : Vin,
                Report = new FixtureGuideReport()
            };
        }
    }

    private sealed class FixtureGuideReport : IGuideValuationReport
    {
        public string Identity => "fixture-report";
        public Task<byte[]> FetchPdfAsync(CancellationToken cancellationToken) => Task.FromResult(Array.Empty<byte>());
    }

    private sealed class CountingHistory(VehicleHistoryCheckResult answer) : IVehicleHistoryCheckProvider
    {
        public int Calls { get; private set; }

        public Task<VehicleHistoryCheckResult> CheckAsync(string registration, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(answer);
        }
    }

    private sealed class PausedHistory : IVehicleHistoryCheckProvider
    {
        public int Calls { get; private set; }
        public TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<VehicleHistoryCheckResult> CheckAsync(string registration, CancellationToken cancellationToken)
        {
            Calls++;
            Started.TrySetResult(true);
            await Release.Task.WaitAsync(cancellationToken);
            return VehicleHistoryCheckResult.Found([]);
        }
    }

    private sealed class RecordedGuideReports : IScheduleGuideValuationReport
    {
        public List<FileGuideValuationReportRequest> Requests { get; } = [];
        public Task ScheduleAsync(FileGuideValuationReportRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.CompletedTask;
        }
    }

    private sealed class UnavailableVinContextFactory : IDbContextFactory<PegasusDbContext>
    {
        public PegasusDbContext CreateDbContext() => throw new InvalidOperationException("Database unavailable.");

        public Task<PegasusDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromException<PegasusDbContext>(new InvalidOperationException("Database unavailable."));
    }
}
