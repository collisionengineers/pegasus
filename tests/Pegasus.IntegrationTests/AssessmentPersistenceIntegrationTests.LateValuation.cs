using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Vehicle;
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
        var check = new RunVehicleHistoryCheck([provider], new EfCaseDataStore(harness.Factory), harness.SaveAssessment);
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
    /// without asking the provider again. An answer no change has blanked, and
    /// one a card holds, stay refused.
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

        // Nothing has been blanked: an answer nobody saved is not handed out again.
        Assert.Null(await ledger.FindClearedAnswerAsync(
            key, CaseWorkSelector.Current, harness.Clock.GetUtcNow(), CancellationToken.None));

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
        await SaveAsync("away", "CD34EFG", null);
        await SaveAsync("back", "AB12CDE", null);

        Assert.Null(await ledger.TryClaimAsync(
            key, actor, harness.Clock.GetUtcNow(), harness.Clock.GetUtcNow().AddMinutes(10), CancellationToken.None));
        var cleared = await ledger.FindClearedAnswerAsync(
            key, CaseWorkSelector.Current, harness.Clock.GetUtcNow(), CancellationToken.None);
        Assert.NotNull(cleared);
        Assert.Equal(answerId, cleared.Id);
        Assert.Equal(17000m, cleared.RetailValue);
        Assert.Equal(16000m, cleared.TradeValue);

        await SaveAsync("again", null, card);

        Assert.Null(await ledger.FindClearedAnswerAsync(
            key, CaseWorkSelector.Current, harness.Clock.GetUtcNow(), CancellationToken.None));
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

    private sealed class PausedHistory : IVehicleHistoryCheckProvider
    {
        public TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<VehicleHistoryCheckResult> CheckAsync(string registration, CancellationToken cancellationToken)
        {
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
