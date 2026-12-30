using System.Globalization;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Tests.Assessment;

public sealed class FetchGuideValuationTests
{
    private static readonly ActionActor Engineer = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);

    [Fact]
    public async Task ASourceWithoutAConnectedProviderIsRefusedBeforeTheCaseIsRead()
    {
        var caseData = new RecordingCaseData();
        var fetch = Fetch([], caseData, new RecordingSchedule(), new RecordingVins());

        await Assert.ThrowsAsync<GuideValuationProviderUnavailableException>(() =>
            fetch.ExecuteAsync(Request(ValuationSource.Glasses), default));

        Assert.Equal(0, caseData.Reads);
    }

    [Theory]
    [InlineData(ValuationSource.EngineersValue)]
    [InlineData(ValuationSource.AiMarketResearch)]
    [InlineData(ValuationSource.ManualMarketResearch)]
    public async Task OnlyAGuideSourceCanBeFetched(ValuationSource source)
    {
        var fetch = Fetch([], new RecordingCaseData(), new RecordingSchedule(), new RecordingVins());

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            fetch.ExecuteAsync(Request(source), default));
    }

    /// <summary>
    /// The Case says which sources are connected before Get valuation is
    /// pressed (operator, 28 September 2026): only a guide source with a
    /// registered provider is.
    /// </summary>
    [Fact]
    public void OnlyAGuideSourceWithAProviderIsConnected()
    {
        var fetch = Fetch(
            [new StubProvider(ValuationSource.Brego)], new RecordingCaseData(), new RecordingSchedule(), new RecordingVins());

        Assert.True(fetch.IsConnected(ValuationSource.Brego));
        Assert.False(fetch.IsConnected(ValuationSource.Glasses));
        Assert.False(fetch.IsConnected(ValuationSource.EngineersValue));
        Assert.False(Fetch([], new RecordingCaseData(), new RecordingSchedule(), new RecordingVins())
            .IsConnected(ValuationSource.Brego));
    }

    [Fact]
    public async Task AnActorWithoutCaseworkOrAnEmptyKeyIsRefused()
    {
        var fetch = Fetch([], new RecordingCaseData(), new RecordingSchedule(), new RecordingVins());
        var reader = ActionActor.SystemWorker("valuation-worker");

        await Assert.ThrowsAsync<StaffAuthorizationException>(() =>
            fetch.ExecuteAsync(Request(ValuationSource.Brego) with { Actor = reader }, default));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            fetch.ExecuteAsync(Request(ValuationSource.Brego) with { OperationKey = " " }, default));
    }

    /// <summary>
    /// Every valuation's own report is filed on the Case (operator, 1 October
    /// 2026): the figures are answered and the report's filing is handed on
    /// with the registration and month it was valued for.
    /// </summary>
    [Fact]
    public async Task AValuationWithAReportAnswersTheFiguresAndSchedulesTheReport()
    {
        var report = new StubReport("glass-stock:33636950");
        var schedule = new RecordingSchedule();
        var request = Request(ValuationSource.Glasses);
        var fetch = Fetch(
            [new AnsweringProvider(ValuationSource.Glasses, report)],
            new RecordingCaseData(Valued(request.CaseId, "KY12CAB", 69000)),
            schedule,
            new RecordingVins());

        var quote = await fetch.ExecuteAsync(request, default);

        Assert.Equal(17717m, quote.RetailValue);
        var scheduled = Assert.Single(schedule.Requests);
        Assert.Equal(request.CaseId, scheduled.CaseId);
        Assert.Equal(ValuationSource.Glasses, scheduled.Source);
        Assert.Equal("KY12CAB", scheduled.Registration);
        Assert.Equal(new DateOnly(2026, 9, 1), scheduled.GuideMonth);
        Assert.Same(report, scheduled.Report);
        Assert.Same(Engineer, scheduled.Actor);
    }

    /// <summary>
    /// A month left out is the month of the work's accepted accident date
    /// (2555), asked of the provider and kept in the ledger; CAP, an undated
    /// Case and an accident month after the current one are the current month
    /// (the clock is May 2031).
    /// </summary>
    [Theory]
    [InlineData(ValuationSource.Glasses, "2031-02-17", "2031-02-01")]
    [InlineData(ValuationSource.Glasses, "2030-12-31", "2030-12-01")]
    [InlineData(ValuationSource.Cap, "2031-02-17", "2031-05-01")]
    [InlineData(ValuationSource.Glasses, null, "2031-05-01")]
    [InlineData(ValuationSource.Glasses, "2031-09-03", "2031-05-01")]
    public async Task AnOmittedMonthIsTheAccidentMonthOfTheSameProjection(
        ValuationSource source, string? accident, string expected)
    {
        var schedule = new RecordingSchedule();
        var ledger = new MemoryLedger();
        var request = Request(source) with { GuideMonth = null };
        var incident = accident is null ? (DateOnly?)null : DateOnly.Parse(accident, CultureInfo.InvariantCulture);
        var fetch = Fetch(
            [new AnsweringProvider(source, new StubReport("glass-stock:1"))],
            new RecordingCaseData(Valued(request.CaseId, "KY12CAB", 69000, incident)),
            schedule,
            new RecordingVins(),
            ledger);

        var quote = await fetch.ExecuteAsync(request, default);

        var month = DateOnly.Parse(expected, CultureInfo.InvariantCulture);
        Assert.Equal(month, quote.GuideMonth);
        Assert.Equal(month, Assert.Single(schedule.Requests).GuideMonth);
        Assert.Equal(month, Assert.Single(ledger.Answered).GuideMonth);
    }

    /// <summary>A month entered is asked as entered, whatever the accident month.</summary>
    [Fact]
    public async Task AnEnteredMonthIsAskedInsteadOfTheAccidentMonth()
    {
        var request = Request(ValuationSource.Glasses) with { GuideMonth = new DateOnly(2031, 4, 9) };
        var fetch = Fetch(
            [new AnsweringProvider(ValuationSource.Glasses, report: null)],
            new RecordingCaseData(Valued(request.CaseId, "KY12CAB", 69000, new DateOnly(2031, 2, 17))),
            new RecordingSchedule(),
            new RecordingVins());

        var quote = await fetch.ExecuteAsync(request, default);

        Assert.Equal(new DateOnly(2031, 4, 1), quote.GuideMonth);
    }

    [Fact]
    public async Task AValuationWithoutAReportSchedulesNothing()
    {
        var schedule = new RecordingSchedule();
        var request = Request(ValuationSource.Glasses);
        var fetch = Fetch(
            [new AnsweringProvider(ValuationSource.Glasses, report: null)],
            new RecordingCaseData(Valued(request.CaseId, "KY12CAB", 69000)),
            schedule,
            new RecordingVins());

        await fetch.ExecuteAsync(request, default);

        Assert.Empty(schedule.Requests);
    }

    /// <summary>
    /// The VIN the source names for the valued vehicle is handed on to fill
    /// the valued work's empty VIN (operator, 7 October 2026).
    /// </summary>
    [Fact]
    public async Task AValuationThatNamesAVinHandsItOnForTheValuedWork()
    {
        var vins = new RecordingVins();
        var request = Request(ValuationSource.Glasses) with { Work = CaseWorkSelector.Primary };
        var fetch = Fetch(
            [new AnsweringProvider(ValuationSource.Glasses, report: null, vin: "TESTVEH0A1B2C3D45")],
            new RecordingCaseData(Valued(request.CaseId, "KY12CAB", 69000)),
            new RecordingSchedule(),
            vins);

        var quote = await fetch.ExecuteAsync(request, default);

        Assert.Equal(17717m, quote.RetailValue);
        var filled = Assert.Single(vins.Fills);
        Assert.Equal((Engineer, request.CaseId, CaseWorkSelector.Primary, "TESTVEH0A1B2C3D45"), filled);
    }

    [Fact]
    public async Task AValuationThatNamesNoVinFillsNothing()
    {
        var vins = new RecordingVins();
        var request = Request(ValuationSource.Glasses);
        var fetch = Fetch(
            [new AnsweringProvider(ValuationSource.Glasses, report: null)],
            new RecordingCaseData(Valued(request.CaseId, "KY12CAB", 69000)),
            new RecordingSchedule(),
            vins);

        await fetch.ExecuteAsync(request, default);

        Assert.Empty(vins.Fills);
    }

    /// <summary>
    /// A source that has answered for the Case is not asked again for the same
    /// month, registration and mileage, so a repeated press costs nothing: an
    /// answer no card holds is given back, and one the card holds is refused.
    /// </summary>
    [Fact]
    public async Task ASourceThatAnsweredIsNotAskedAgainForTheSameMonth()
    {
        var ledger = new MemoryLedger();
        var provider = new CountingProvider();
        var request = Request(ValuationSource.Glasses);
        var month = new DateOnly(2026, 9, 1);
        var key = new GuideValuationFetchKey(
            request.CaseId, ValuationSource.Glasses, month, "KY12CAB", 69000, string.Empty);
        var fetch = Fetch(
            [provider], new RecordingCaseData(Valued(request.CaseId, "KY12CAB", 69000)),
            new RecordingSchedule(), new RecordingVins(), ledger);

        var first = await fetch.ExecuteAsync(request, default);
        // Its save was refused, or the card holds figures typed by hand.
        ledger.SaveCard(ValuationSource.Glasses, month, 18000m, 16000m);
        var unheld = await fetch.ExecuteAsync(request with { OperationKey = "get-valuation-unheld" }, default);
        Assert.Equal(first.AnswerId, unheld.AnswerId);
        Assert.Equal(first.RetailValue, unheld.RetailValue);
        Assert.Equal(first.TradeValue, unheld.TradeValue);

        ledger.SaveCard(ValuationSource.Glasses, month, 17717m, 15600m, key);
        var refused = await Assert.ThrowsAsync<GuideValuationAlreadyFetchedException>(() =>
            fetch.ExecuteAsync(request with { OperationKey = "get-valuation-again" }, default));

        Assert.Equal(ValuationSource.Glasses, refused.ValuationSource);
        Assert.Equal(1, provider.Calls);
    }

    /// <summary>
    /// A card a registration change blanked is filled again from the stored
    /// answer once the registration is back: the same figures and ask, with no
    /// second call to the provider.
    /// </summary>
    [Fact]
    public async Task AnAnswerWhoseCardARegistrationChangeBlankedFillsItAgainWithoutAsking()
    {
        var ledger = new MemoryLedger();
        var provider = new CountingProvider();
        var request = Request(ValuationSource.Glasses);
        var fetch = Fetch(
            [provider], new RecordingCaseData(Valued(request.CaseId, "KY12CAB", 69000)),
            new RecordingSchedule(), new RecordingVins(), ledger);
        var first = await fetch.ExecuteAsync(request, default);
        var month = new DateOnly(2026, 9, 1);
        ledger.SaveCard(
            ValuationSource.Glasses, month, 17717m, 15600m,
            new(request.CaseId, ValuationSource.Glasses, month, "KY12CAB", 69000, string.Empty));
        ledger.ChangeRegistration();

        var again = await fetch.ExecuteAsync(request with { OperationKey = "get-valuation-again" }, default);

        Assert.Equal(first.AnswerId, again.AnswerId);
        Assert.Equal(first.RetailValue, again.RetailValue);
        Assert.Equal(first.TradeValue, again.TradeValue);
        Assert.Equal(first.GuideMonth, again.GuideMonth);
        Assert.Equal(1, provider.Calls);

        // The registration moved on again while the press was read: the stored
        // figures are refused, and nothing is asked.
        var movedOn = Fetch(
            [provider], new RecordingCaseData(Valued(request.CaseId, "KY12CAB", 69000)),
            new RecordingSchedule(), new RecordingVins { Matches = false }, ledger);
        await Assert.ThrowsAsync<Pegasus.Core.Vehicle.StaleVehicleAnswerException>(
            () => movedOn.ExecuteAsync(request with { OperationKey = "get-valuation-moved-on" }, default));
        Assert.Equal(1, provider.Calls);
    }

    /// <summary>
    /// The ask is once per source and guide month, and a corrected
    /// registration or mileage allows one more.
    /// </summary>
    [Theory]
    [InlineData("month")]
    [InlineData("source")]
    [InlineData("mileage")]
    [InlineData("registration")]
    public async Task AnotherMonthSourceOrVehicleFactIsAskedAgain(string change)
    {
        var ledger = new MemoryLedger();
        var glasses = new CountingProvider();
        var brego = new CountingProvider(source: ValuationSource.Brego);
        var request = Request(ValuationSource.Glasses);
        await Fetch(
                [glasses, brego], new RecordingCaseData(Valued(request.CaseId, "KY12CAB", 69000)),
                new RecordingSchedule(), new RecordingVins(), ledger)
            .ExecuteAsync(request, default);

        var again = change switch
        {
            "month" => request with { GuideMonth = new DateOnly(2026, 8, 1) },
            "source" => request with { Source = ValuationSource.Brego },
            _ => request,
        };
        var facts = change switch
        {
            "mileage" => Valued(request.CaseId, "KY12CAB", 71000),
            "registration" => Valued(request.CaseId, "KY12CAC", 69000),
            _ => Valued(request.CaseId, "KY12CAB", 69000),
        };
        await Fetch([glasses, brego], new RecordingCaseData(facts), new RecordingSchedule(), new RecordingVins(), ledger)
            .ExecuteAsync(again, default);

        Assert.Equal(2, glasses.Calls + brego.Calls);
        Assert.Equal(2, ledger.Answered.Count);
    }

    /// <summary>
    /// The registration is compared without spacing or case, and a later
    /// month is valued as the current one, so neither makes a second ask.
    /// </summary>
    [Fact]
    public async Task ARespacedRegistrationOrALaterMonthIsTheSameAsk()
    {
        var ledger = new MemoryLedger();
        var provider = new CountingProvider();
        var request = Request(ValuationSource.Glasses) with { GuideMonth = new DateOnly(2031, 5, 1) };
        var first = await Fetch(
                [provider], new RecordingCaseData(Valued(request.CaseId, "KY12CAB", 69000)),
                new RecordingSchedule(), new RecordingVins(), ledger)
            .ExecuteAsync(request, default);

        var fetch = Fetch(
            [provider], new RecordingCaseData(Valued(request.CaseId, "ky12 cab", 69000)),
            new RecordingSchedule(), new RecordingVins(), ledger);
        var respaced = await fetch.ExecuteAsync(request, default);
        var later = await fetch.ExecuteAsync(request with { GuideMonth = new DateOnly(2031, 7, 1) }, default);

        Assert.Equal(first.AnswerId, respaced.AnswerId);
        Assert.Equal(first.AnswerId, later.AnswerId);

        Assert.Equal(1, provider.Calls);
    }

    /// <summary>
    /// CAP is valued only as it stands today, so every ask of it is the
    /// current month's whatever month was sent: another month is not
    /// a second ask.
    /// </summary>
    [Fact]
    public async Task ASourceValuedOnlyTodayIsAskedOnceWhateverMonthIsSent()
    {
        var provider = new CountingProvider(source: ValuationSource.Cap);
        var request = Request(ValuationSource.Cap);
        var fetch = Fetch(
            [provider], new RecordingCaseData(Valued(request.CaseId, "KY12CAB", 69000)),
            new RecordingSchedule(), new RecordingVins());

        var first = await fetch.ExecuteAsync(request, default);
        var otherMonth = await fetch.ExecuteAsync(request with { GuideMonth = new DateOnly(2026, 8, 1) }, default);

        Assert.Equal(first.AnswerId, otherMonth.AnswerId);
        Assert.Equal(1, provider.Calls);
    }

    /// <summary>
    /// Only an answer with figures uses the ask: a provider that cannot answer
    /// or cannot value the vehicle leaves it for the next press.
    /// </summary>
    [Theory]
    [InlineData("age")]
    [InlineData("down")]
    public async Task AnAskThatAnswersNoFiguresIsAskedAgain(string answer)
    {
        var ledger = new MemoryLedger();
        var request = Request(ValuationSource.Glasses);
        var caseData = new RecordingCaseData(Valued(request.CaseId, "KY12CAB", 69000));
        Exception failure = answer == "age"
            ? new GuideValuationNotValuedException(ValuationSource.Glasses, GuideValuationNotValuedReason.VehicleAge)
            : new GuideValuationProviderUnavailableException(ValuationSource.Glasses);
        await Assert.ThrowsAsync(
            failure.GetType(),
            () => Fetch([new CountingProvider(failure)], caseData, new RecordingSchedule(), new RecordingVins(), ledger)
                .ExecuteAsync(request, default));

        var provider = new CountingProvider();
        await Fetch([provider], caseData, new RecordingSchedule(), new RecordingVins(), ledger)
            .ExecuteAsync(request, default);

        Assert.Equal(1, provider.Calls);
        Assert.Single(ledger.Answered);
    }

    /// <summary>
    /// The figures are the paid answer, so a report that cannot be scheduled
    /// afterwards still leaves the ask used: the next press gives them back.
    /// </summary>
    [Fact]
    public async Task AnAnswerWhoseReportFailsIsStillUsed()
    {
        var ledger = new MemoryLedger();
        var provider = new CountingProvider();
        var request = Request(ValuationSource.Glasses);
        var caseData = new RecordingCaseData(Valued(request.CaseId, "KY12CAB", 69000));
        var reporting = new AnsweringProvider(ValuationSource.Glasses, new StubReport("glass-stock:1"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Fetch([reporting], caseData, new ThrowingSchedule(), new RecordingVins(), ledger)
                .ExecuteAsync(request, default));

        var again = await Fetch([provider], caseData, new RecordingSchedule(), new RecordingVins(), ledger)
            .ExecuteAsync(request, default);

        Assert.Equal(17717m, again.RetailValue);
        Assert.Equal(15600m, again.TradeValue);
        Assert.Equal(0, provider.Calls);
    }

    /// <summary>
    /// A second press while the first is still asking is refused without a
    /// second ask, so two presses at once are charged once.
    /// </summary>
    [Fact]
    public async Task APressWhileTheSourceIsAskingIsRefused()
    {
        var ledger = new MemoryLedger();
        var provider = new CountingProvider();
        var request = Request(ValuationSource.Glasses);
        var key = GuideValuationFetchPolicy.Key(
            request.CaseId, request.Source, request.GuideMonth!.Value, "KY12CAB", 69000, null,
            DateOnly.FromDateTime(Now.UtcDateTime));
        Assert.NotNull(await ledger.TryClaimAsync(key, Engineer, Now, Now.AddMinutes(10), default));

        await Assert.ThrowsAsync<GuideValuationAlreadyFetchedException>(() =>
            Fetch(
                    [provider], new RecordingCaseData(Valued(request.CaseId, "KY12CAB", 69000)),
                    new RecordingSchedule(), new RecordingVins(), ledger)
                .ExecuteAsync(request, default));

        Assert.Equal(0, provider.Calls);
    }

    /// <summary>
    /// A month Glass's has already answered for staff, whose answer no card
    /// holds, is recorded by the automatic request without asking Glass's again.
    /// </summary>
    [Fact]
    public async Task AnAutomaticRequestForAMonthAlreadyAnsweredRecordsThatAnswerUnasked()
    {
        var caseId = Guid.NewGuid();
        var ledger = new MemoryLedger();
        var provider = new CountingProvider();
        var caseData = new RecordingCaseData(Valued(caseId, "KY12CAB", 69000));
        var paid = await Fetch([provider], caseData, new RecordingSchedule(), new RecordingVins(), ledger)
            .ExecuteAsync(Request(ValuationSource.Glasses) with { CaseId = caseId, GuideMonth = new DateOnly(2031, 5, 1) }, default);
        var store = new RecordingAutomaticStore(Open());

        var outcome = await Automatic(provider, caseData, store, ledger: ledger)
            .ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), default);

        Assert.Equal(AutomaticRequestOutcome.Recorded, outcome);
        Assert.Equal(1, provider.Calls);
        Assert.Equal(paid.AnswerId, Assert.Single(store.Recorded).Card.PricedAtFetchId);
    }

    /// <summary>
    /// A Case's one automatic
    /// request is Get valuation run by the system for the current work and the
    /// month of its accepted accident date (February, with the clock in May),
    /// made as the Glass's recorder; its figures are
    /// recorded as the card a Save records, with no mileage, and the request is
    /// marked asked before Glass's is asked and settled after.
    /// </summary>
    [Fact]
    public async Task AnAutomaticRequestRecordsTheGlassCardForTheAccidentMonth()
    {
        var caseId = Guid.NewGuid();
        var schedule = new RecordingSchedule();
        var store = new RecordingAutomaticStore(Open());
        var run = Automatic(
            new AnsweringProvider(ValuationSource.Glasses, new StubReport("glass-stock:1")),
            new RecordingCaseData(Valued(caseId, "KY12CAB", 69000, new DateOnly(2031, 2, 17))),
            store,
            schedule: schedule);

        var outcome = await run.ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), default);

        Assert.Equal(AutomaticRequestOutcome.Recorded, outcome);
        Assert.Equal(["begin", "record", "complete:Recorded"], store.Steps);
        var (actor, card) = Assert.Single(store.Recorded);
        Assert.Same(AutomaticRequestPolicy.Actor(AutomaticRequestKind.GlassesValuation), actor);
        Assert.Equal(ActorKind.Automation, actor.Kind);
        // Existing rows and history carry the Glass's recorder's identifier.
        Assert.Equal("glass-valuation", actor.SubjectId);
        Assert.Equal(ValuationSource.Glasses, card.Source);
        Assert.Equal(new DateOnly(2031, 2, 1), card.GuideMonth);
        Assert.Equal(new DateOnly(2031, 2, 1), Assert.Single(schedule.Requests).GuideMonth);
        Assert.Equal(new DateOnly(2031, 5, 14), card.Date);
        Assert.Equal(17717m, card.RetailValue);
        Assert.Equal(15600m, card.TradeValue);
        Assert.Null(card.Mileage);
        // The card is stored with the ask that priced it.
        Assert.NotNull(card.PricedAtFetchId);
        Assert.Same(actor, Assert.Single(schedule.Requests).Actor);
    }

    /// <summary>
    /// The request waits, asking nothing of Glass's, while the registration or
    /// mileage is not yet accepted (as the vehicle lookup waits for a
    /// registration, and so a mileage the lookup fills is the one valued), and
    /// while anyone holds the Case's edit lease, because system work yields to
    /// a held lease.
    /// </summary>
    [Theory]
    [InlineData("registration")]
    [InlineData("lease")]
    public async Task AnAutomaticRequestWaitsWithoutAskingGlass(string reason)
    {
        var caseId = Guid.NewGuid();
        var provider = new CountingProvider();
        var store = new RecordingAutomaticStore(reason == "lease" ? Open() with { EditLeaseExpiresAtUtc = Now.AddMinutes(5) } : Open());
        var registration = reason == "registration" ? " " : "KY12CAB";

        var outcome = await Automatic(provider, new RecordingCaseData(Valued(caseId, registration, 69000)), store)
            .ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), default);

        Assert.Equal(AutomaticRequestOutcome.Waiting, outcome);
        Assert.Equal(0, provider.Calls);
        Assert.Equal([$"defer:{Now + AutomaticRequestPolicy.Wait:O}"], store.Steps);
    }

    /// <summary>
    /// A valuation waits, a minute at a time and counted, while a file that
    /// arrived with the Case has no reading outcome (D13: "Wait until the
    /// documents and pictures that arrived with the Case have been read ...
    /// then ask on whatever figure stands"), and asks once the files are read.
    /// </summary>
    [Fact]
    public async Task AValuationWaitsForTheFilesThatArrivedWithTheCaseToBeRead()
    {
        var caseId = Guid.NewGuid();
        var provider = new CountingProvider();
        var unread = new RecordingAutomaticStore(Open() with { DocumentsUnread = true });

        var waiting = await Automatic(provider, new RecordingCaseData(Valued(caseId, "KY12CAB", 69000)), unread)
            .ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), default);

        Assert.Equal(AutomaticRequestOutcome.Waiting, waiting);
        Assert.Equal(0, provider.Calls);
        Assert.Equal([$"defer-reading:{Now + AutomaticRequestPolicy.Wait:O}"], unread.Steps);

        var read = new RecordingAutomaticStore(Open());
        var asked = await Automatic(provider, new RecordingCaseData(Valued(caseId, "KY12CAB", 69000)), read)
            .ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), default);

        Assert.Equal(AutomaticRequestOutcome.Recorded, asked);
        Assert.Equal(1, provider.Calls);
    }

    /// <summary>
    /// A file that never gets an outcome cannot hold a valuation for ever: after
    /// <see cref="AutomaticRequestPolicy.ReadingWaitLimit"/> waits it asks on
    /// whatever figure stands. The history check never waits for files.
    /// </summary>
    [Fact]
    public async Task TheWaitForTheFilesIsBounded()
    {
        var caseId = Guid.NewGuid();
        var provider = new CountingProvider();
        var spent = Open() with
        {
            DocumentsUnread = true,
            ReadingWaits = AutomaticRequestPolicy.ReadingWaitLimit,
        };

        Assert.Equal(10, AutomaticRequestPolicy.ReadingWaitLimit);
        Assert.True(AutomaticRequestPolicy.WaitsForReading(
            AutomaticRequestKind.GlassesValuation, spent with { ReadingWaits = 9 }));
        Assert.False(AutomaticRequestPolicy.WaitsForReading(AutomaticRequestKind.GlassesValuation, spent));
        Assert.False(AutomaticRequestPolicy.WaitsForReading(
            AutomaticRequestKind.VehicleHistoryCheck, spent with { ReadingWaits = 0 }));

        var outcome = await Automatic(
                provider, new RecordingCaseData(Valued(caseId, "KY12CAB", 69000)), new RecordingAutomaticStore(spent))
            .ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), default);

        Assert.Equal(AutomaticRequestOutcome.Recorded, outcome);
        Assert.Equal(1, provider.Calls);
    }

    /// <summary>A wait for another reason (the facts, the lease) is not a wait for the files and is not counted.</summary>
    [Fact]
    public async Task AWaitForTheLeaseIsNotCountedAsAWaitForTheFiles()
    {
        var caseId = Guid.NewGuid();
        var store = new RecordingAutomaticStore(Open() with { EditLeaseExpiresAtUtc = Now.AddMinutes(5) });

        await Automatic(new CountingProvider(), new RecordingCaseData(Valued(caseId, "KY12CAB", 69000)), store)
            .ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), default);

        Assert.Equal([$"defer:{Now + AutomaticRequestPolicy.Wait:O}"], store.Steps);
    }

    /// <summary>
    /// The ten checks count only the waits for the files: a check that waits
    /// for the facts or for a held edit lease while files are unread is not one,
    /// so the files still get their ten once the other reason has gone.
    /// </summary>
    [Theory]
    [InlineData("files", true)]
    [InlineData("lease", false)]
    [InlineData("facts", false)]
    public async Task OnlyAWaitForTheFilesSpendsTheTen(string reason, bool counted)
    {
        var caseId = Guid.NewGuid();
        var target = Open() with
        {
            DocumentsUnread = true,
            EditLeaseExpiresAtUtc = reason == "lease" ? Now.AddMinutes(5) : null,
        };
        var store = new RecordingAutomaticStore(target);
        var caseData = new RecordingCaseData(Valued(caseId, "KY12CAB", reason == "facts" ? null : 69000));

        await Automatic(new CountingProvider(), caseData, store)
            .ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), default);

        Assert.Equal(
            [$"{(counted ? "defer-reading" : "defer")}:{Now + AutomaticRequestPolicy.Wait:O}"], store.Steps);
    }

    /// <summary>A lapsed lease is nobody's, so it does not hold the request.</summary>
    [Fact]
    public void ALapsedLeaseDoesNotHoldTheAutomaticRequest() =>
        Assert.False(AutomaticRequestPolicy.Waits(
            AutomaticRequestKind.GlassesValuation,
            Open() with { EditLeaseExpiresAtUtc = Now.AddSeconds(-1) },
            hasVehicleFacts: true,
            Now));

    /// <summary>
    /// A valuation does not wait for a state that accepts an assessment save:
    /// as Glass's does today, it records on a Held Case.
    /// </summary>
    [Fact]
    public void AValuationDoesNotWaitForAWritableAssessment() =>
        Assert.False(AutomaticRequestPolicy.Waits(
            AutomaticRequestKind.GlassesValuation,
            Open() with { AcceptsAssessment = false },
            hasVehicleFacts: true,
            Now));

    /// <summary>
    /// A request is settled unasked when the switch is off, when this
    /// host has no Glass's provider, and when the Case is closed or its current
    /// work already holds a Glass's card.
    /// </summary>
    [Theory]
    [InlineData("off", AutomaticRequestOutcome.SwitchedOff)]
    [InlineData("offline", AutomaticRequestOutcome.Unavailable)]
    [InlineData("closed", AutomaticRequestOutcome.NotNeeded)]
    [InlineData("card", AutomaticRequestOutcome.NotNeeded)]
    public async Task AnAutomaticRequestIsSettledUnasked(string reason, AutomaticRequestOutcome expected)
    {
        var caseId = Guid.NewGuid();
        var provider = new CountingProvider();
        var store = new RecordingAutomaticStore(reason switch
        {
            "closed" => Open() with { IsOpen = false },
            "card" => Open() with { HoldsAnswer = true },
            _ => Open(),
        });
        IGuideValuationProvider connected = reason == "offline" ? new StubProvider(ValuationSource.Brego) : provider;

        var outcome = await Automatic(
                connected,
                new RecordingCaseData(Valued(caseId, "KY12CAB", 69000)),
                store,
                enabled: reason != "off")
            .ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), default);

        Assert.Equal(expected, outcome);
        Assert.Equal(0, provider.Calls);
        Assert.Equal([$"complete:{expected}"], store.Steps);
    }

    /// <summary>
    /// Every kind's request is settled unasked while its switch is off: a request is made only while its switch is on.
    /// </summary>
    [Theory]
    [InlineData("glass", AutomaticRequestKind.GlassesValuation)]
    [InlineData("brego", AutomaticRequestKind.BregoValuation)]
    [InlineData("cazana", AutomaticRequestKind.CazanaValuation)]
    [InlineData("cap", AutomaticRequestKind.CapValuation)]
    [InlineData("history", AutomaticRequestKind.VehicleHistoryCheck)]
    public async Task SwitchedOffSettlesUnasked(string row, AutomaticRequestKind kind)
    {
        Assert.False(string.IsNullOrWhiteSpace(row));
        var caseId = Guid.NewGuid();
        var provider = new CountingProvider(source: AutomaticRequestPolicy.Source(kind) ?? ValuationSource.Glasses);
        var store = new RecordingAutomaticStore(Open());

        var outcome = await Automatic(
                provider,
                new RecordingCaseData(Valued(caseId, "KY12CAB", 69000)),
                store,
                enabled: false)
            .ExecuteAsync(new(WorkItem, caseId, kind), default);

        Assert.Equal(AutomaticRequestOutcome.SwitchedOff, outcome);
        Assert.Equal(0, provider.Calls);
        Assert.Empty(store.TargetsRead);
        Assert.Equal(["complete:SwitchedOff"], store.Steps);
    }

    /// <summary>
    /// Brego, Cazana and CAP are asked as Glass's is, made as the source's own
    /// Automation recorder: Brego's and Cazana's card for the month of the
    /// accepted accident date (February, with the clock in May), and CAP's for
    /// the current month, because CAP values only as it stands today.
    /// </summary>
    [Theory]
    [InlineData("brego", AutomaticRequestKind.BregoValuation, ValuationSource.Brego, "brego-valuation", 2)]
    [InlineData("cazana", AutomaticRequestKind.CazanaValuation, ValuationSource.Cazana, "cazana-valuation", 2)]
    [InlineData("cap", AutomaticRequestKind.CapValuation, ValuationSource.Cap, "cap-valuation", 5)]
    public async Task AnotherSourcesRequestRecordsItsOwnCard(
        string row, AutomaticRequestKind kind, ValuationSource source, string actorId, int month)
    {
        Assert.False(string.IsNullOrWhiteSpace(row));
        var caseId = Guid.NewGuid();
        var store = new RecordingAutomaticStore(Open());

        var outcome = await Automatic(
                new AnsweringProvider(source, null),
                new RecordingCaseData(Valued(caseId, "KY12CAB", 69000, new DateOnly(2031, 2, 17))),
                store)
            .ExecuteAsync(new(WorkItem, caseId, kind), default);

        Assert.Equal(AutomaticRequestOutcome.Recorded, outcome);
        Assert.Equal([kind], store.TargetsRead);
        var (actor, card) = Assert.Single(store.Recorded);
        Assert.Same(AutomaticRequestPolicy.Actor(kind), actor);
        Assert.Equal(ActorKind.Automation, actor.Kind);
        Assert.Equal(actorId, actor.SubjectId);
        Assert.Equal(source, card.Source);
        Assert.Equal(new DateOnly(2031, month, 1), card.GuideMonth);
    }

    /// <summary>
    /// A work that holds no accepted accident date gets no automatic Glass's,
    /// Brego or Cazana valuation ("no auto value", operator, 30 December 2026):
    /// the begun request ends unasked, with nothing recorded, and is settled
    /// for good.
    /// </summary>
    [Theory]
    [InlineData(AutomaticRequestKind.GlassesValuation, ValuationSource.Glasses)]
    [InlineData(AutomaticRequestKind.BregoValuation, ValuationSource.Brego)]
    [InlineData(AutomaticRequestKind.CazanaValuation, ValuationSource.Cazana)]
    public async Task AWorkWithNoAccidentDateGetsNoAutomaticValuation(
        AutomaticRequestKind kind, ValuationSource source)
    {
        var caseId = Guid.NewGuid();
        var provider = new CountingProvider(source: source);
        var store = new RecordingAutomaticStore(Open());

        var outcome = await Automatic(
                provider, new RecordingCaseData(Valued(caseId, "KY12CAB", 69000, incident: null)), store)
            .ExecuteAsync(new(WorkItem, caseId, kind), default);

        Assert.Equal(AutomaticRequestOutcome.Waiting, outcome);
        Assert.Equal(0, provider.Calls);
        Assert.Empty(store.Recorded);
        Assert.Equal<string>(["begin", "complete:Waiting"], store.Steps);
    }

    /// <summary>
    /// CAP values only as it stands today, so its automatic request does not
    /// depend on the accident date: a work with none is asked in the current
    /// month.
    /// </summary>
    [Fact]
    public async Task AWorkWithNoAccidentDateStillGetsItsAutomaticCapValuation()
    {
        var caseId = Guid.NewGuid();
        var store = new RecordingAutomaticStore(Open());

        var outcome = await Automatic(
                new AnsweringProvider(ValuationSource.Cap, null),
                new RecordingCaseData(Valued(caseId, "KY12CAB", 69000, incident: null)),
                store)
            .ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.CapValuation), default);

        Assert.Equal(AutomaticRequestOutcome.Recorded, outcome);
        Assert.Equal(new DateOnly(2031, 5, 1), Assert.Single(store.Recorded).Card.GuideMonth);
    }

    /// <summary>
    /// The month an automatic valuation is asked in is the accident month, a
    /// later accident month being the current one; with no accepted accident
    /// date there is none, except for CAP, which is always the current month.
    /// </summary>
    [Theory]
    [InlineData(ValuationSource.Glasses, "2031-02-17", "2031-02-01")]
    [InlineData(ValuationSource.Glasses, "2030-12-31", "2030-12-01")]
    [InlineData(ValuationSource.Glasses, "2031-09-03", "2031-05-01")]
    [InlineData(ValuationSource.Glasses, null, null)]
    [InlineData(ValuationSource.Brego, null, null)]
    [InlineData(ValuationSource.Cazana, null, null)]
    [InlineData(ValuationSource.Cap, "2031-02-17", "2031-05-01")]
    [InlineData(ValuationSource.Cap, null, "2031-05-01")]
    public void TheAutomaticValuationMonthIsTheAccidentMonth(
        ValuationSource source, string? accident, string? expected)
    {
        var incident = accident is null ? (DateOnly?)null : DateOnly.Parse(accident, CultureInfo.InvariantCulture);
        var data = Valued(Guid.NewGuid(), "KY12CAB", 69000, incident);

        var month = AutomaticRequestPolicy.ValuationMonth(source, data, new DateOnly(2031, 5, 14));

        Assert.Equal(
            expected is null ? (DateOnly?)null : DateOnly.Parse(expected, CultureInfo.InvariantCulture),
            month);
    }

    /// <summary>
    /// A vehicle Glass's cannot value settles the request with nothing
    /// recorded: it is not asked again, and any later valuation is
    /// staff-started.
    /// </summary>
    [Fact]
    public async Task AnAutomaticRequestForAVehicleGlassCannotValueIsSettledOnce()
    {
        var caseId = Guid.NewGuid();
        var store = new RecordingAutomaticStore(Open());
        var provider = new CountingProvider(
            new GuideValuationNotValuedException(ValuationSource.Glasses, GuideValuationNotValuedReason.VehicleAge));

        var outcome = await Automatic(provider, new RecordingCaseData(Valued(caseId, "KY12CAB", 69000)), store)
            .ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), default);

        Assert.Equal(AutomaticRequestOutcome.NotValued, outcome);
        Assert.Equal(1, provider.Calls);
        Assert.Empty(store.Recorded);
        Assert.Equal(["begin", "complete:NotValued"], store.Steps);
        Assert.Equal(GuideValuationNotValuedReason.VehicleAge, Assert.Single(store.NotValuedReasons));
    }

    /// <summary>
    /// Glass's not answering is asked once more two minutes later, with
    /// nothing settled ("Retry 'unavailable' once", operator, 8 December 2026);
    /// whatever the second ask answers settles the request, so a second
    /// unavailable answer settles it with nothing recorded.
    /// </summary>
    [Fact]
    public async Task AnAutomaticRequestGlassCannotAnswerIsAskedOnceMoreTwoMinutesLater()
    {
        var caseId = Guid.NewGuid();
        var store = new RecordingAutomaticStore(Open());
        var caseData = new RecordingCaseData(Valued(caseId, "KY12CAB", 69000));
        var provider = new CountingProvider(new GuideValuationProviderUnavailableException(ValuationSource.Glasses));
        var askAgain = $"ask-again:{Now + AutomaticRequestPolicy.AskAgainAfter:O}";

        var first = await Automatic(provider, caseData, store)
            .ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), default);

        Assert.Equal(TimeSpan.FromMinutes(2), AutomaticRequestPolicy.AskAgainAfter);
        Assert.Equal(AutomaticRequestOutcome.Waiting, first);
        Assert.Equal(1, provider.Calls);
        Assert.Equal(["begin", askAgain], store.Steps);
        Assert.Empty(store.NotValuedReasons);

        var second = await Automatic(provider, caseData, store)
            .ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), default);

        Assert.Equal(AutomaticRequestOutcome.Unavailable, second);
        Assert.Equal(2, provider.Calls);
        Assert.Empty(store.Recorded);
        Assert.Equal(["begin", askAgain, "begin", "complete:Unavailable"], store.Steps);
        Assert.Null(Assert.Single(store.NotValuedReasons));
    }

    /// <summary>A Glass's request asked again records the card when Glass's answers the second time.</summary>
    [Fact]
    public async Task AnAutomaticRequestAskedAgainRecordsTheCardGlassGives()
    {
        var caseId = Guid.NewGuid();
        var store = new RecordingAutomaticStore(Open());
        var caseData = new RecordingCaseData(Valued(caseId, "KY12CAB", 69000));
        await Automatic(
                new CountingProvider(new GuideValuationProviderUnavailableException(ValuationSource.Glasses)),
                caseData,
                store)
            .ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), default);

        var outcome = await Automatic(new CountingProvider(), caseData, store)
            .ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), default);

        Assert.Equal(AutomaticRequestOutcome.Recorded, outcome);
        var (_, card) = Assert.Single(store.Recorded);
        Assert.Equal(ValuationSource.Glasses, card.Source);
        Assert.Equal(17717m, card.RetailValue);
        Assert.Equal(
            ["begin", $"ask-again:{Now + AutomaticRequestPolicy.AskAgainAfter:O}", "begin", "record", "complete:Recorded"],
            store.Steps);
    }

    /// <summary>
    /// An ask again is for the work the first ask began on: an Audit made
    /// current between the first failure and the ask again does not move it,
    /// so its facts are read, Glass's is asked and its card is recorded on the
    /// Inspection's work.
    /// </summary>
    [Fact]
    public async Task AnAskAgainStaysOnTheInspectionWhenAnAuditBecomesCurrent()
    {
        var caseId = Guid.NewGuid();
        var store = new RecordingAutomaticStore(Open()) { BegunWork = caseId };
        var caseData = new RecordingCaseData(Valued(caseId, "KY12CAB", 69000));
        await Automatic(
                new CountingProvider(new GuideValuationProviderUnavailableException(ValuationSource.Glasses)),
                caseData,
                store)
            .ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), default);
        // The Audit is current now: a first ask would begin on it.
        store.BegunWork = Guid.NewGuid();
        var readsBefore = caseData.Selectors.Count;

        var outcome = await Automatic(new CountingProvider(), caseData, store)
            .ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), default);

        Assert.Equal(AutomaticRequestOutcome.Recorded, outcome);
        Assert.Equal(caseId, Assert.Single(store.RecordedOn));
        Assert.All(caseData.Selectors.Skip(readsBefore), work => Assert.Equal(CaseWorkSelector.Primary, work));
    }

    /// <summary>
    /// Only Glass's is asked again: Brego not answering settles its request at
    /// once, as every other kind's does.
    /// </summary>
    [Fact]
    public async Task AnotherSourceThatCannotAnswerIsSettledOnce()
    {
        var caseId = Guid.NewGuid();
        var store = new RecordingAutomaticStore(Open());
        var provider = new CountingProvider(
            new GuideValuationProviderUnavailableException(ValuationSource.Brego), ValuationSource.Brego);

        var outcome = await Automatic(provider, new RecordingCaseData(Valued(caseId, "KY12CAB", 69000)), store)
            .ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.BregoValuation), default);

        Assert.Equal(AutomaticRequestOutcome.Unavailable, outcome);
        Assert.Equal(1, provider.Calls);
        Assert.Equal(["begin", "complete:Unavailable"], store.Steps);
        Assert.False(AutomaticRequestPolicy.AsksAgain(
            AutomaticRequestKind.CapValuation, AutomaticRequestOutcome.Unavailable,
            new AutomaticRequestClaim(WorkItem, Guid.NewGuid(), false)));
        Assert.False(AutomaticRequestPolicy.AsksAgain(
            AutomaticRequestKind.GlassesValuation, AutomaticRequestOutcome.NotValued,
            new AutomaticRequestClaim(WorkItem, Guid.NewGuid(), false)));
        Assert.False(AutomaticRequestPolicy.AsksAgain(
            AutomaticRequestKind.GlassesValuation,
            AutomaticRequestOutcome.Unavailable,
            new AutomaticRequestClaim(WorkItem, Guid.NewGuid(), true)));
    }

    /// <summary>
    /// The Glass's card says why its automatic valuation is empty while the work
    /// holds no Glass's valuation, for a vehicle Glass's cannot value (with its
    /// reason) or for Glass's being unavailable; never for another outcome or
    /// another kind's request.
    /// </summary>
    [Fact]
    public void OnlyAnEmptyGlassValuationShowsTheNotice()
    {
        var notValued = new AutomaticRequestSettlement(
            AutomaticRequestOutcome.NotValued, GuideValuationNotValuedReason.NoVehicleData);
        var unavailable = new AutomaticRequestSettlement(AutomaticRequestOutcome.Unavailable, null);
        const AutomaticRequestKind glasses = AutomaticRequestKind.GlassesValuation;

        Assert.True(AutomaticRequestPolicy.ShowsEmptyNotice(glasses, notValued, holdsValuation: false));
        Assert.True(AutomaticRequestPolicy.ShowsEmptyNotice(glasses, unavailable, holdsValuation: false));
        Assert.False(AutomaticRequestPolicy.ShowsEmptyNotice(glasses, notValued, holdsValuation: true));
        Assert.False(AutomaticRequestPolicy.ShowsEmptyNotice(glasses, unavailable, holdsValuation: true));
        Assert.False(AutomaticRequestPolicy.ShowsEmptyNotice(
            glasses, notValued with { NotValuedReason = null }, holdsValuation: false));
        Assert.False(AutomaticRequestPolicy.ShowsEmptyNotice(
            glasses, new(AutomaticRequestOutcome.NotNeeded, null), holdsValuation: false));
        Assert.False(AutomaticRequestPolicy.ShowsEmptyNotice(
            glasses, new(AutomaticRequestOutcome.Recorded, null), holdsValuation: false));
        Assert.False(AutomaticRequestPolicy.ShowsEmptyNotice(
            AutomaticRequestKind.BregoValuation, unavailable, holdsValuation: false));
    }

    /// <summary>
    /// Glass's answering that it holds no data for the plate settles the
    /// request as not valued and keeps that typed reason with it, not a
    /// bare "not valued" that cannot be told from a vehicle too old to value.
    /// </summary>
    [Theory]
    [InlineData(GuideValuationNotValuedReason.NoVehicleData)]
    [InlineData(GuideValuationNotValuedReason.MileageTooHigh)]
    [InlineData(GuideValuationNotValuedReason.Declined)]
    public async Task AnAutomaticRequestKeepsTheReasonTheProviderGaveForNotValuing(
        GuideValuationNotValuedReason reason)
    {
        var caseId = Guid.NewGuid();
        var store = new RecordingAutomaticStore(Open());
        var provider = new CountingProvider(new GuideValuationNotValuedException(ValuationSource.Glasses, reason));

        var outcome = await Automatic(provider, new RecordingCaseData(Valued(caseId, "KY12CAB", 69000)), store)
            .ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), default);

        Assert.Equal(AutomaticRequestOutcome.NotValued, outcome);
        Assert.Equal(reason, Assert.Single(store.NotValuedReasons));
    }

    /// <summary>
    /// A mileage that goes from A to B and back to A gives A's stored answer
    /// once the card has moved on to B's (D8: "we need to make sure this is
    /// allowed on valuations as well when the mileage changes"). The answer the
    /// card holds is refused, and no mileage is paid for twice.
    /// </summary>
    [Fact]
    public async Task AMileageThatReturnsToAnEarlierFigureGivesItsStoredAnswerOnceTheCardMovedOn()
    {
        var ledger = new MemoryLedger();
        var provider = new MileagePricedProvider();
        var request = Request(ValuationSource.Glasses);
        var month = new DateOnly(2026, 9, 1);

        async Task<GuideValuationQuote> AskAsync(long mileage) =>
            await Fetch(
                    [provider], new RecordingCaseData(Valued(request.CaseId, "KY12CAB", mileage)),
                    new RecordingSchedule(), new RecordingVins(), ledger)
                .ExecuteAsync(request, default);

        GuideValuationFetchKey KeyOf(long mileage) => new(
            request.CaseId, ValuationSource.Glasses, month, "KY12CAB", mileage, string.Empty);

        await AskAsync(69000);
        var card = ledger.SaveCard(ValuationSource.Glasses, month, 69000 / 4m, 69000 / 5m, KeyOf(69000));
        // The card is A's answer: A is refused, and B's unsaved answer is given back.
        await Assert.ThrowsAsync<GuideValuationAlreadyFetchedException>(() => AskAsync(69000));
        Assert.Equal(71000 / 4m, (await AskAsync(71000)).RetailValue);
        Assert.Equal(71000 / 4m, (await AskAsync(71000)).RetailValue);
        await Assert.ThrowsAsync<GuideValuationAlreadyFetchedException>(() => AskAsync(69000));

        ledger.TieCard(card, KeyOf(71000));
        Assert.Equal(69000 / 4m, (await AskAsync(69000)).RetailValue);
        await Assert.ThrowsAsync<GuideValuationAlreadyFetchedException>(() => AskAsync(71000));

        Assert.Equal(2, provider.Calls);
    }

    /// <summary>
    /// A second work on the same Case asking at an unchanged mileage is
    /// refused as it always was: the key holds no work, and the card its work
    /// copied is tied to the same answer.
    /// </summary>
    [Fact]
    public async Task ASecondWorkAskingAtAnUnchangedMileageIsRefusedAsBefore()
    {
        var ledger = new MemoryLedger();
        var provider = new CountingProvider();
        var inspection = Request(ValuationSource.Glasses) with { Work = CaseWorkSelector.Primary };
        var audit = inspection with { Work = CaseWorkSelector.Current };

        async Task AskAsync(FetchGuideValuationRequest request, long mileage) =>
            await Fetch(
                    [provider], new RecordingCaseData(Valued(request.CaseId, "KY12CAB", mileage)),
                    new RecordingSchedule(), new RecordingVins(), ledger)
                .ExecuteAsync(request, default);

        await AskAsync(inspection, 69000);
        ledger.SaveCard(
            ValuationSource.Glasses,
            new DateOnly(2026, 9, 1),
            17717m,
            15600m,
            new(inspection.CaseId, ValuationSource.Glasses, new DateOnly(2026, 9, 1), "KY12CAB", 69000, string.Empty));
        await Assert.ThrowsAsync<GuideValuationAlreadyFetchedException>(() => AskAsync(audit, 69000));
        await AskAsync(audit, 71000);

        Assert.Equal(2, provider.Calls);
    }

    /// <summary>
    /// An answer a card still holds is never asked again: an Inspection's card
    /// at A stays when its copy on the Audit moves on to B, so pressing A from
    /// the Inspection is refused, and once no card holds A its stored answer is
    /// given with no second ask.
    /// </summary>
    [Fact]
    public async Task AnAnswerAnyWorksCardStillHoldsIsNotAskedAgain()
    {
        var ledger = new MemoryLedger();
        var provider = new MileagePricedProvider();
        var request = Request(ValuationSource.Glasses);
        var month = new DateOnly(2026, 9, 1);

        async Task AskAsync(long mileage) =>
            await Fetch(
                    [provider], new RecordingCaseData(Valued(request.CaseId, "KY12CAB", mileage)),
                    new RecordingSchedule(), new RecordingVins(), ledger)
                .ExecuteAsync(request, default);

        GuideValuationFetchKey KeyOf(long mileage) => new(
            request.CaseId, ValuationSource.Glasses, month, "KY12CAB", mileage, string.Empty);

        await AskAsync(69000);
        var inspection = ledger.SaveCard(ValuationSource.Glasses, month, 69000 / 4m, 69000 / 5m, KeyOf(69000));
        var audit = ledger.SaveCard(ValuationSource.Glasses, month, 69000 / 4m, 69000 / 5m, KeyOf(69000));
        await AskAsync(71000);
        ledger.TieCard(audit, KeyOf(71000));

        // The Audit's card is B's and is later than A, but the Inspection's still holds A.
        await Assert.ThrowsAsync<GuideValuationAlreadyFetchedException>(() => AskAsync(69000));
        Assert.Equal(2, provider.Calls);

        // Once no card holds A, its stored answer is given.
        ledger.TieCard(inspection, KeyOf(71000));
        await AskAsync(69000);
        Assert.Equal(2, provider.Calls);
    }

    /// <summary>
    /// An automatic request keeps the work it began on, whichever is current
    /// after: the ask reads the facts of that work, and its card is recorded on it.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnAutomaticRequestKeepsTheWorkItBeganOn(bool primary)
    {
        var caseId = Guid.NewGuid();
        var caseData = new RecordingCaseData(Valued(caseId, "KY12CAB", 69000));
        var store = new RecordingAutomaticStore(Open());
        if (primary)
        {
            store.BegunWork = caseId;
        }

        var outcome = await Automatic(new CountingProvider(), caseData, store)
            .ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), default);

        Assert.Equal(AutomaticRequestOutcome.Recorded, outcome);
        Assert.Equal(store.BegunWork, Assert.Single(store.RecordedOn));
        // The fact read before it began is the current work's; the ask reads the begun work's.
        Assert.Equal(
            primary ? CaseWorkSelector.Primary : CaseWorkSelector.Current,
            caseData.Selectors[^1]);
    }

    /// <summary>
    /// Readiness is read again on the work the request began on: where that
    /// work holds no accepted mileage the request ends as waiting, settled and
    /// never asked, rather than throwing after it was marked asked.
    /// </summary>
    [Fact]
    public async Task ARequestWhoseBegunWorkHasNoMileageEndsWaitingAndIsNeverAsked()
    {
        var caseId = Guid.NewGuid();
        var provider = new CountingProvider();
        var store = new RecordingAutomaticStore(Open());
        var caseData = new RecordingCaseData(
            Valued(caseId, "KY12CAB", 69000),
            afterTheFirstRead: Valued(caseId, "KY12CAB", mileage: null));

        var outcome = await Automatic(provider, caseData, store)
            .ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), default);

        Assert.Equal(AutomaticRequestOutcome.Waiting, outcome);
        Assert.Equal(0, provider.Calls);
        Assert.Empty(store.Recorded);
        Assert.Equal<string>(["begin", "complete:Waiting"], store.Steps);
    }

    /// <summary>
    /// The same whole miles is one ask whatever the unit text or the unit: an
    /// empty unit is miles, and 50,000 miles is 80,467 kilometres; another
    /// mileage, and a unit that cannot be read, are other asks.
    /// </summary>
    [Theory]
    [InlineData("", 50000, true)]
    [InlineData("Miles", 50000, true)]
    [InlineData("miles ", 50000, true)]
    [InlineData("mi", 50000, true)]
    [InlineData("km", 80467, true)]
    [InlineData("Kilometres", 80467, true)]
    [InlineData("miles", 50001, false)]
    [InlineData("km", 50000, false)]
    public void TheSameWholeMilesIsOneAskWhateverItsUnitText(string unit, long mileage, bool same)
    {
        var caseId = Guid.NewGuid();
        var today = new DateOnly(2026, 9, 14);
        var prior = GuideValuationFetchPolicy.Key(
            caseId, ValuationSource.Glasses, today, "KY12 CAB", 50000, string.Empty, today);
        var asked = GuideValuationFetchPolicy.Key(
            caseId, ValuationSource.Glasses, today, "KY12CAB", mileage, unit, today);

        Assert.Equal(same, prior == asked);
        Assert.Equal(same, GuideValuationFetchPolicy.SameMileage(50000, string.Empty, mileage, unit));
    }

    /// <summary>A unit that is stated and unreadable is its own ask, never taken for miles.</summary>
    [Fact]
    public void AnUnreadableUnitIsItsOwnAsk()
    {
        var caseId = Guid.NewGuid();
        var today = new DateOnly(2026, 9, 14);

        Assert.NotEqual(
            GuideValuationFetchPolicy.Key(caseId, ValuationSource.Glasses, today, "KY12CAB", 50000, "furlongs", today),
            GuideValuationFetchPolicy.Key(caseId, ValuationSource.Glasses, today, "KY12CAB", 50000, string.Empty, today));
        Assert.True(GuideValuationFetchPolicy.SameMileage(50000, "Furlongs", 50000, "furlongs "));
    }

    /// <summary>
    /// The facts can go between the readiness read after Begin and the fetch's
    /// own read: the request ends as waiting, nothing is asked or recorded, and
    /// it is never left marked asked with no outcome.
    /// </summary>
    [Fact]
    public async Task ARequestWhoseFactsGoBetweenTheReadinessReadAndTheFetchEndsWaiting()
    {
        var caseId = Guid.NewGuid();
        var provider = new CountingProvider();
        var store = new RecordingAutomaticStore(Open());
        var valued = Valued(caseId, "KY12CAB", 69000);
        var caseData = new RecordingCaseData(
            valued, afterTheFirstRead: valued, afterTheSecondRead: Valued(caseId, "KY12CAB", mileage: null));

        var outcome = await Automatic(provider, caseData, store)
            .ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), default);

        Assert.Equal(AutomaticRequestOutcome.Waiting, outcome);
        Assert.Equal(0, provider.Calls);
        Assert.Equal(3, caseData.Reads);
        Assert.Empty(store.Recorded);
        Assert.Equal<string>(["begin", "complete:Waiting"], store.Steps);
    }

    [Fact]
    public async Task AnAutomaticAnswerForAnEarlierRegistrationIsKeptButNotRecorded()
    {
        var caseId = Guid.NewGuid();
        var ledger = new MemoryLedger();
        var data = new RecordingCaseData(Valued(caseId, "KY12CAB", 69000));
        var store = new RecordingAutomaticStore(Open());
        var fetch = Fetch([new CountingProvider()], data, new RecordingSchedule(), new RecordingVins { Matches = false }, ledger);
        var runner = AutomaticRequestDoubles.Runner(fetch, data, store, Now, ledger: ledger);

        var outcome = await runner.ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), default);

        Assert.Equal(AutomaticRequestOutcome.NotRecorded, outcome);
        Assert.Empty(store.Recorded);
        Assert.Single(await ledger.AnswersAsync(caseId, default));
        Assert.Equal<string>(["begin", "complete:NotRecorded"], store.Steps);
    }

    /// <summary>
    /// Each answer keeps the mileage and the unit it was asked at and the
    /// figures it gave, and the cards tied to it, so a card can be tied to its ask.
    /// </summary>
    [Fact]
    public async Task AnAnswerKeepsWhatItWasAskedAtAndWhatItGave()
    {
        var ledger = new MemoryLedger();
        var request = Request(ValuationSource.Brego);
        await Fetch(
                [new CountingProvider(source: ValuationSource.Brego)],
                new RecordingCaseData(Valued(request.CaseId, "ky12 cab", 69000)),
                new RecordingSchedule(), new RecordingVins(), ledger)
            .ExecuteAsync(request, default);

        var answer = Assert.Single(await ledger.AnswersAsync(request.CaseId, default));

        Assert.Equal(ValuationSource.Brego, answer.Source);
        Assert.Equal(new DateOnly(2026, 9, 1), answer.GuideMonth);
        Assert.Equal("KY12CAB", answer.Registration);
        Assert.Equal(69000, answer.Mileage);
        Assert.Equal("miles", answer.MileageUnit);
        Assert.Equal(17717m, answer.RetailValue);
        Assert.Equal(15600m, answer.TradeValue);
        Assert.Empty(answer.CardIds);
    }

    /// <summary>A request another pass has already started is not asked again.</summary>
    [Fact]
    public async Task AnAutomaticRequestAlreadyStartedIsNotAskedAgain()
    {
        var caseId = Guid.NewGuid();
        var provider = new CountingProvider();
        var store = new RecordingAutomaticStore(Open(), begins: false);

        var outcome = await Automatic(provider, new RecordingCaseData(Valued(caseId, "KY12CAB", 69000)), store)
            .ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), default);

        Assert.Equal(AutomaticRequestOutcome.NotRecorded, outcome);
        Assert.Equal(0, provider.Calls);
        Assert.Equal(["begin"], store.Steps);
    }

    [Fact]
    public async Task AnUnexpectedReadFailureBeforeProviderAccessAsksOnceMoreThenSucceeds()
    {
        var caseId = Guid.NewGuid();
        var clock = new FixedAutomaticClock(Now);
        var provider = new CountingProvider();
        var store = new RecordingAutomaticStore(Open());
        var failure = new InvalidOperationException("Case data read failed.");
        var caseData = new RecordingCaseData(
            Valued(caseId, "KY12CAB", 69000),
            afterTheFirstRead: Valued(caseId, "KY12CAB", 69000),
            failOnRead: 3,
            readFailure: failure);
        var runner = Automatic(provider, caseData, store, clock: clock);

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runner.ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), default));

        Assert.Same(failure, thrown);
        Assert.Equal(0, provider.Calls);
        Assert.Equal(
            ["begin", $"ask-again:{Now + AutomaticRequestPolicy.ProcessingLeaseDuration:O}"],
            store.Steps);

        clock.Advance(AutomaticRequestPolicy.ProcessingLeaseDuration);
        var second = await runner.ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), default);

        Assert.Equal(AutomaticRequestOutcome.Recorded, second);
        Assert.Equal(1, provider.Calls);
    }

    [Fact]
    public async Task AQuoteWithoutACommittedAnswerAsksOnceMoreAndNeverAThirdTime()
    {
        var caseId = Guid.NewGuid();
        var clock = new FixedAutomaticClock(Now);
        var provider = new CountingProvider();
        var store = new RecordingAutomaticStore(Open());
        var failure = new InvalidOperationException("Answer write failed.");
        var ledger = new MemoryLedger { MarkAnsweredFailure = failure };
        var runner = Automatic(
            provider,
            new RecordingCaseData(Valued(caseId, "KY12CAB", 69000)),
            store,
            ledger: ledger,
            clock: clock);

        // Attempt 1: provider answers, MarkAnsweredAsync throws before the answer is recorded;
        // the row leaves processing for the one retry and the original exception propagates for logging.
        var firstThrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runner.ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), default));
        Assert.Same(failure, firstThrown);
        Assert.Equal(1, provider.Calls);
        Assert.Empty(ledger.Answered);
        Assert.Equal(
            ["begin", $"ask-again:{Now + AutomaticRequestPolicy.ProcessingLeaseDuration:O}"],
            store.Steps);

        // Attempt 2 after ClaimDuration: lapsed Asking claim is taken over for the one retry;
        // a second failure ends the request as Unavailable, propagates for logging, and never asks a third time.
        clock.Advance(AutomaticRequestPolicy.ProcessingLeaseDuration);
        var secondThrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runner.ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), default));
        Assert.Same(failure, secondThrown);
        Assert.Equal(2, provider.Calls);
        Assert.Empty(ledger.Answered);
        Assert.Equal(
            ["begin", $"ask-again:{Now + AutomaticRequestPolicy.ProcessingLeaseDuration:O}", "begin", "complete:Unavailable"],
            store.Steps);

        var third = await runner.ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), default);
        Assert.Equal(AutomaticRequestOutcome.NotRecorded, third);
        Assert.Equal(2, provider.Calls);
    }

    [Theory]
    [InlineData(AutomaticRequestKind.GlassesValuation, ValuationSource.Glasses)]
    [InlineData(AutomaticRequestKind.BregoValuation, ValuationSource.Brego)]
    [InlineData(AutomaticRequestKind.CazanaValuation, ValuationSource.Cazana)]
    [InlineData(AutomaticRequestKind.CapValuation, ValuationSource.Cap)]
    public async Task AnUnexpectedFailureOnAnyAutomaticValuationAsksOnceMoreThenEndsUnavailable(
        AutomaticRequestKind kind,
        ValuationSource source)
    {
        var caseId = Guid.NewGuid();
        var clock = new FixedAutomaticClock(Now);
        var failure = new InvalidOperationException("Unexpected provider fault.");
        var provider = new CountingProvider(failure, source);
        var store = new RecordingAutomaticStore(Open());
        var runner = Automatic(provider, new RecordingCaseData(Valued(caseId, "KY12CAB", 69000)), store, clock: clock);

        var firstThrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runner.ExecuteAsync(new(WorkItem, caseId, kind), default));
        Assert.Same(failure, firstThrown);
        Assert.Equal(1, provider.Calls);

        clock.Advance(AutomaticRequestPolicy.ProcessingLeaseDuration);
        var secondThrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runner.ExecuteAsync(new(WorkItem, caseId, kind), default));
        Assert.Same(failure, secondThrown);
        Assert.Equal(2, provider.Calls);
        Assert.Equal(
            ["begin", $"ask-again:{Now + AutomaticRequestPolicy.ProcessingLeaseDuration:O}", "begin", "complete:Unavailable"],
            store.Steps);

        var third = await runner.ExecuteAsync(new(WorkItem, caseId, kind), default);
        Assert.Equal(AutomaticRequestOutcome.NotRecorded, third);
        Assert.Equal(2, provider.Calls);
    }

    [Fact]
    public async Task HostShutdownCancellationIsRethrownAndLeavesRowProcessingForRestartRecovery()
    {
        var caseId = Guid.NewGuid();
        var clock = new FixedAutomaticClock(Now);
        using var cts = new CancellationTokenSource();
        var cancellation = new OperationCanceledException("Host shutting down.", cts.Token);
        var provider = new CountingProvider(cancellation);
        var store = new RecordingAutomaticStore(Open());
        var runner = Automatic(
            provider,
            new RecordingCaseData(Valued(caseId, "KY12CAB", 69000)),
            store,
            clock: clock);

        cts.Cancel();
        var thrown = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            runner.ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), cts.Token));

        Assert.Same(cancellation, thrown);
        Assert.Equal(1, provider.Calls);
        Assert.Equal(["begin"], store.Steps);
        Assert.Equal(0, await runner.RecoverStaleProcessingAsync(default));

        clock.Advance(AutomaticRequestPolicy.ProcessingLeaseDuration);
        Assert.Equal(1, await runner.RecoverStaleProcessingAsync(default));
        Assert.Equal(0, await runner.RecoverStaleProcessingAsync(default));
    }

    [Fact]
    public async Task ACommittedAnswerWithFailedFollowUpRecordsTheStoredAnswerWhenMileageAndMonthChange()
    {
        var caseId = Guid.NewGuid();
        // 22:55 UTC on 31 May 2031 is 23:55 BST in London (May); ten minutes later is 00:05 on 1 June (June).
        var clock = new FixedAutomaticClock(new DateTimeOffset(2031, 5, 31, 22, 55, 0, TimeSpan.Zero));
        var provider = new AnsweringProvider(ValuationSource.Glasses, new StubReport("automatic-report"));
        var store = new RecordingAutomaticStore(Open());
        var ledger = new MemoryLedger();
        var caseData = new RecordingCaseData(Valued(caseId, "KY12CAB", 69000));
        var runner = Automatic(
            provider,
            caseData,
            store,
            schedule: new ThrowingSchedule(),
            ledger: ledger,
            clock: clock);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runner.ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), default));
        Assert.Equal(1, provider.Calls);
        Assert.Empty(store.Recorded);
        var stored = Assert.Single(await ledger.AnswersAsync(caseId, default));
        Assert.Equal("KY12CAB", stored.Registration);
        Assert.Equal(69000, stored.Mileage);
        Assert.Equal(new DateOnly(2031, 5, 1), stored.GuideMonth);

        // Change the mileage and cross midnight in London into June only after the first ask has thrown.
        caseData.Current = Valued(caseId, "KY12CAB", 74000);
        clock.Advance(AutomaticRequestPolicy.ProcessingLeaseDuration);
        var second = await runner.ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), default);
        Assert.Equal(AutomaticRequestOutcome.Recorded, second);
        Assert.Equal(1, provider.Calls);
        var recorded = Assert.Single(store.Recorded);
        Assert.Equal(17717m, recorded.Card.RetailValue);
        Assert.Equal(15600m, recorded.Card.TradeValue);
        Assert.Equal(new DateOnly(2031, 5, 1), recorded.Card.GuideMonth);
        Assert.Equal(stored.Id, recorded.Card.PricedAtFetchId);
    }

    [Fact]
    public async Task ACommittedAnswerIsNotRecordedWhenRegistrationChangedBetweenAsks()
    {
        var caseId = Guid.NewGuid();
        var clock = new FixedAutomaticClock(new DateTimeOffset(2031, 5, 31, 22, 55, 0, TimeSpan.Zero));
        var provider = new AnsweringProvider(ValuationSource.Glasses, new StubReport("automatic-report"));
        var store = new RecordingAutomaticStore(Open());
        var ledger = new MemoryLedger();
        var log = new RecordingAutomaticRequestLog();
        var caseData = new RecordingCaseData(Valued(caseId, "KY12CAB", 69000));
        var runner = Automatic(
            provider,
            caseData,
            store,
            schedule: new ThrowingSchedule(),
            ledger: ledger,
            clock: clock,
            log: log);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runner.ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), default));
        Assert.Equal(1, provider.Calls);
        Assert.Empty(store.Recorded);
        var stored = Assert.Single(await ledger.AnswersAsync(caseId, default));
        Assert.Equal("KY12CAB", stored.Registration);

        // Correct the Case's registration after the first ask: the stored answer belongs to another vehicle,
        // so the retry must not record it, must not ask again, and must end Unavailable with a log entry.
        caseData.Current = Valued(caseId, "AB99XYZ", 69000);
        clock.Advance(AutomaticRequestPolicy.ProcessingLeaseDuration);
        var second = await runner.ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), default);
        Assert.Equal(AutomaticRequestOutcome.Unavailable, second);
        Assert.Equal(1, provider.Calls);
        Assert.Empty(store.Recorded);
        Assert.Equal("complete:Unavailable", store.Steps[^1]);
        var entry = Assert.Single(log.RegistrationChanges);
        Assert.Equal((caseId, AutomaticRequestKind.GlassesValuation, "KY12CAB", (string?)"AB99XYZ"), entry);
    }

    [Fact]
    public async Task RestartAfterCommittedAnswerRecoversAndRecordsStoredAnswerWithZeroSecondProviderCall()
    {
        var caseId = Guid.NewGuid();
        var clock = new FixedAutomaticClock(Now);
        var provider = new AnsweringProvider(ValuationSource.Glasses, new StubReport("automatic-report"));
        var store = new RecordingAutomaticStore(Open());
        var ledger = new MemoryLedger();
        using var cts = new CancellationTokenSource();
        var runner = Automatic(
            provider,
            new RecordingCaseData(Valued(caseId, "KY12CAB", 69000)),
            store,
            schedule: new CancellingSchedule(cts),
            ledger: ledger,
            clock: clock);

        // Simulate host shutdown firing immediately after MarkAnsweredAsync committed.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            runner.ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), cts.Token));
        Assert.Equal(1, provider.Calls);
        Assert.Single(ledger.Answered);
        Assert.Empty(store.Recorded);
        Assert.Equal(["begin"], store.Steps);

        // After the 10-minute lease expires, recovery re-queues and the retry records the stored answer.
        clock.Advance(AutomaticRequestPolicy.ProcessingLeaseDuration);
        Assert.Equal(1, await runner.RecoverStaleProcessingAsync(default));
        var outcome = await runner.ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), default);
        Assert.Equal(AutomaticRequestOutcome.Recorded, outcome);
        Assert.Equal(1, provider.Calls);
        Assert.Single(store.Recorded);
    }

    [Fact]
    public async Task ARecordedCardWithFailedSettlementIsNotAskedAgainAutomatically()
    {
        var caseId = Guid.NewGuid();
        var provider = new CountingProvider();
        var store = new RecordingAutomaticStore(Open())
        {
            CompleteFailure = new InvalidOperationException("Completion write failed.")
        };
        var runner = Automatic(
            provider,
            new RecordingCaseData(Valued(caseId, "KY12CAB", 69000)),
            store);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runner.ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), default));

        Assert.Equal(1, provider.Calls);
        Assert.Single(store.Recorded);
        Assert.Equal(
            AutomaticRequestOutcome.NotRecorded,
            await runner.ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), default));
        Assert.Equal(1, provider.Calls);
        Assert.Single(store.Recorded);
    }

    /// <summary>
    /// A card tied to the ask that priced it is flagged only once the work's
    /// mileage is no longer the one it was asked at; a card staff typed, tied to
    /// no ask, is not.
    /// </summary>
    [Fact]
    public async Task ACardIsAdvisedOnOnlyOnceTheWorkMileageIsNotTheOneItWasAskedAt()
    {
        var ledger = new MemoryLedger();
        var request = Request(ValuationSource.Glasses);
        await Fetch(
                [new CountingProvider()], new RecordingCaseData(Valued(request.CaseId, "KY12CAB", 69000)),
                new RecordingSchedule(), new RecordingVins(), ledger)
            .ExecuteAsync(request, default);
        var month = new DateOnly(2026, 9, 1);
        var cardId = ledger.SaveCard(
            ValuationSource.Glasses, month, 17717m, 15600m,
            new(request.CaseId, ValuationSource.Glasses, month, "KY12CAB", 69000, string.Empty));
        var typedId = ledger.SaveCard(ValuationSource.Glasses, month, 17000m, 15600m);
        var fetched = new CaseValuation(
            cardId,
            request.CaseId,
            new ValuationDetails(
                ValuationSource.Glasses, new DateOnly(2031, 5, 14), new TimeOnly(9, 30), null, 17717m, 15600m, month),
            "test",
            Now);
        var typed = fetched with { ValuationId = typedId, Details = fetched.Details with { RetailValue = 17000m } };

        async Task<IReadOnlyList<ValuationSource>> SourcesAsync(long mileage, CaseValuation card) =>
            await new ListValuationsToAskAgain(
                    new Cards(card),
                    new RecordingCaseData(Valued(request.CaseId, "KY12CAB", mileage)),
                    ledger)
                .ExecuteAsync(request.CaseId, CaseWorkSelector.Current, default);

        Assert.Empty(await SourcesAsync(69000, fetched));
        Assert.Equal([ValuationSource.Glasses], await SourcesAsync(71500, fetched));
        Assert.Empty(await SourcesAsync(71500, typed));
    }

    private sealed class Cards(CaseValuation card) : IListCaseValuations
    {
        public Task<IReadOnlyList<CaseValuation>> ExecuteAsync(
            Guid caseId, CaseWorkSelector work, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CaseValuation>>([card]);
    }

    private static readonly DateTimeOffset Now = new(2031, 5, 14, 9, 30, 0, TimeSpan.Zero);

    private static readonly Guid WorkItem = Guid.NewGuid();

    private static AutomaticRequestTarget Open() => AutomaticRequestDoubles.Open();

    private static RunAutomaticRequest Automatic(
        IGuideValuationProvider provider,
        RecordingCaseData caseData,
        RecordingAutomaticStore store,
        bool enabled = true,
        IScheduleGuideValuationReport? schedule = null,
        MemoryLedger? ledger = null,
        TimeProvider? clock = null,
        IAutomaticRequestLog? log = null)
    {
        var activeLedger = ledger ?? new MemoryLedger();
        return AutomaticRequestDoubles.Runner(
            Fetch([provider], caseData, schedule ?? new RecordingSchedule(), new RecordingVins(), activeLedger, clock),
            caseData,
            store,
            Now,
            enabled,
            clock: clock,
            ledger: activeLedger,
            log: log);
    }

    private static FetchGuideValuation Fetch(
        IEnumerable<IGuideValuationProvider> providers,
        ICaseDataQueries caseData,
        IScheduleGuideValuationReport schedule,
        IFillGlassVin vins,
        MemoryLedger? ledger = null,
        TimeProvider? clock = null) =>
        new(providers, caseData, schedule, vins, ledger ?? new MemoryLedger(), clock ?? new FixedClock(Now));

    private static FetchGuideValuationRequest Request(ValuationSource source) => new(
        Guid.NewGuid(),
        3,
        Engineer,
        "get-valuation-test",
        "opaque-live-case-lease",
        source,
        new DateOnly(2026, 9, 14));

    /// <summary>
    /// A work whose accepted accident date falls in the clock's month (May
    /// 2031), so its accident month and the current month are the same one.
    /// </summary>
    private static CaseDataProjection Valued(Guid caseId, string registration, long? mileage) =>
        Valued(caseId, registration, mileage, new DateOnly(2031, 5, 3));

    /// <summary>A work with the accident date given, or with none.</summary>
    private static CaseDataProjection Valued(
        Guid caseId, string registration, long? mileage, DateOnly? incident)
    {
        var text = new CaseField<string>(null, null, null);
        var date = new CaseField<DateOnly>(null, null, null);
        var source = new CaseDataSource(CaseDataSourceKind.StaffCorrection, "test", "Test", "test", 1);
        return new(
            new CaseIdentity(caseId, "QDOS", 2031, 1, "QDOS3100001"),
            new(null, null, null, null, null, null, null, null, null),
            DateTimeOffset.UnixEpoch,
            1,
            CaseLifecycleState.Review,
            new(new(false, false), new(false, "test", 1)),
            new(text),
            new(text, text, text),
            new(text),
            new(
                new(new(registration, CaseDataValueKind.Fact, source), null, null),
                text,
                text,
                text,
                mileage is { } miles
                    ? new(new(miles, CaseDataValueKind.Fact, source), null, null)
                    : new(null, null, null),
                text),
            new(
                incident is { } incidentDate
                    ? new CaseField<DateOnly>(new(incidentDate, CaseDataValueKind.Fact, source), null, null)
                    : date,
                text),
            new(new DateOnly(1970, 1, 1), new CaseField<bool>(null, null, null)),
            new(date, date, text, new(null, null, null)));
    }

    private sealed class StubProvider(ValuationSource source) : IGuideValuationProvider
    {
        public ValuationSource Source => source;

        public Task<GuideValuationQuote> GetAsync(GuideValuationRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class AnsweringProvider(
        ValuationSource source, IGuideValuationReport? report, string? vin = null) : IGuideValuationProvider
    {
        public int Calls { get; private set; }

        public ValuationSource Source => source;

        public Task<GuideValuationQuote> GetAsync(GuideValuationRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new GuideValuationQuote(17717m, 15600m, request.GuideMonth, request.Mileage)
            {
                Report = report,
                Vin = vin,
            });
        }
    }

    /// <summary>A provider whose figures follow the mileage, so two asks never give a card the same figures.</summary>
    private sealed class MileagePricedProvider : IGuideValuationProvider
    {
        public int Calls { get; private set; }

        public ValuationSource Source => ValuationSource.Glasses;

        public Task<GuideValuationQuote> GetAsync(GuideValuationRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(
                new GuideValuationQuote(request.Mileage / 4m, request.Mileage / 5m, request.GuideMonth, request.Mileage));
        }
    }

    private sealed class CountingProvider(
        Exception? failure = null, ValuationSource source = ValuationSource.Glasses) : IGuideValuationProvider
    {
        public int Calls { get; private set; }

        public ValuationSource Source => source;

        public Task<GuideValuationQuote> GetAsync(GuideValuationRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            return failure is null
                ? Task.FromResult(new GuideValuationQuote(17717m, 15600m, request.GuideMonth, request.Mileage))
                : Task.FromException<GuideValuationQuote>(failure);
        }
    }

    /// <summary>
    /// The ledger's contract in memory: a key is one row; an answered key is
    /// never claimed again; and a card is tied to an answer when a save stores it
    /// (<see cref="SaveCard"/>, <see cref="TieCard"/>), as the database holds them.
    /// </summary>
    private sealed class MemoryLedger : IGuideValuationFetchLedger
    {
        private readonly List<Row> _rows = [];
        private readonly Dictionary<Guid, (ValuationSource Source, DateOnly Month, decimal? Retail, decimal? Trade, Guid? Answer)> _cards = [];
        private int _order;

        public IReadOnlyCollection<GuideValuationFetchKey> Answered =>
            [.. _rows.Where(row => row.Answered).Select(row => row.Key)];

        public Exception? MarkAnsweredFailure { get; init; }

        /// <summary>A registration change blanks every card: none holds an answer after it.</summary>
        public void ChangeRegistration()
        {
            foreach (var id in _cards.Keys.ToArray())
            {
                _cards[id] = _cards[id] with { Retail = null, Trade = null, Answer = null };
            }
        }

        public Task<GuideValuationAnswer?> FindUnheldAnswerAsync(
            GuideValuationFetchKey key,
            CaseWorkSelector work,
            DateTimeOffset nowUtc,
            CancellationToken cancellationToken)
        {
            var row = _rows.Find(item => Same(item.Key, key)
                && item.Answered
                && item.Expires <= nowUtc
                && _cards.Values.All(card => card.Answer != item.Id));
            return Task.FromResult<GuideValuationAnswer?>(row is null
                ? null
                : new GuideValuationAnswer(
                    row.Id,
                    row.Key.Source,
                    row.QuotedMonth ?? row.Key.GuideMonth,
                    row.Key.Registration,
                    row.Key.Mileage,
                    row.Key.MileageUnit,
                    row.Retail,
                    row.Trade,
                    row.AnsweredAt!.Value,
                    []));
        }

        /// <summary>A card of the Case holding figures: tied to the answer of <paramref name="tiedTo"/>, or to none.</summary>
        public Guid SaveCard(
            ValuationSource source, DateOnly month, decimal retail, decimal trade, GuideValuationFetchKey? tiedTo = null)
        {
            var id = Guid.NewGuid();
            _cards[id] = (source, month, retail, trade, tiedTo is null ? null : RowOf(tiedTo).Id);
            return id;
        }

        /// <summary>A save of an existing card with the figures of an answer: the card is tied to that answer.</summary>
        public void TieCard(Guid cardId, GuideValuationFetchKey answer)
        {
            var row = RowOf(answer);
            _cards[cardId] = _cards[cardId] with { Retail = row.Retail, Trade = row.Trade, Answer = row.Id };
        }

        public Task<string?> TryClaimAsync(
            GuideValuationFetchKey key,
            ActionActor actor,
            DateTimeOffset nowUtc,
            DateTimeOffset claimExpiresAtUtc,
            CancellationToken cancellationToken)
        {
            var token = Guid.NewGuid().ToString("N");
            var index = _rows.FindIndex(row => Same(row.Key, key));
            if (index < 0)
            {
                _rows.Add(new Row(Guid.NewGuid(), key, actor.SubjectId, token, false, claimExpiresAtUtc, null, null, null, 0, null));
                return Task.FromResult<string?>(token);
            }

            var row = _rows[index];
            if (row.Expires > nowUtc || row.Answered)
            {
                return Task.FromResult<string?>(null);
            }

            _rows[index] = row with
            {
                ActorSubjectId = actor.SubjectId,
                Token = token,
                Expires = claimExpiresAtUtc,
            };
            return Task.FromResult<string?>(token);
        }

        public Task<Guid?> MarkAnsweredAsync(
            GuideValuationFetchKey key,
            string claimToken,
            ActionActor actor,
            decimal retailValue,
            decimal tradeValue,
            DateOnly quotedMonth,
            DateTimeOffset nowUtc,
            CancellationToken cancellationToken)
        {
            if (MarkAnsweredFailure is { } failure)
            {
                return Task.FromException<Guid?>(failure);
            }

            var index = _rows.FindIndex(row => Same(row.Key, key) && row.Token == claimToken);
            if (index >= 0)
            {
                var row = _rows[index] with
                {
                    ActorSubjectId = actor.SubjectId,
                    Answered = true,
                    Expires = nowUtc,
                    Retail = retailValue,
                    Trade = tradeValue,
                    QuotedMonth = new DateOnly(quotedMonth.Year, quotedMonth.Month, 1),
                    AnsweredAt = nowUtc,
                    Order = ++_order,
                };
                _rows[index] = row;
                return Task.FromResult<Guid?>(row.Id);
            }

            return Task.FromResult<Guid?>(null);
        }

        public Task ReleaseAsync(GuideValuationFetchKey key, string claimToken, CancellationToken cancellationToken)
        {
            _rows.RemoveAll(row => Same(row.Key, key) && row.Token == claimToken && !row.Answered);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<GuideValuationAnswer>> AnswersAsync(Guid caseId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<GuideValuationAnswer>>(
                [
                    .. _rows
                        .Where(row => row.Answered && row.Retail is not null && row.Key.CaseId == caseId)
                        .OrderBy(row => row.Order)
                        .Select(row => new GuideValuationAnswer(
                            row.Id,
                            row.Key.Source,
                            row.Key.GuideMonth,
                            row.Key.Registration,
                            row.Key.Mileage,
                            row.Key.MileageUnit,
                            row.Retail,
                            row.Trade,
                            row.AnsweredAt!.Value,
                            [.. _cards.Where(card => card.Value.Answer == row.Id).Select(card => card.Key)])),
                ]);

        public Task<GuideValuationAnswer?> FindLatestAnswerByActorAsync(
            Guid caseId,
            ValuationSource source,
            ActionActor actor,
            CancellationToken cancellationToken)
        {
            var row = _rows
                .Where(item => item.Answered
                    && item.Retail is not null
                    && item.Trade is not null
                    && item.Key.CaseId == caseId
                    && item.Key.Source == source
                    && string.Equals(item.ActorSubjectId, actor.SubjectId, StringComparison.Ordinal)
                    && _cards.Values.All(card => card.Answer != item.Id))
                .OrderByDescending(item => item.Order)
                .FirstOrDefault();
            return Task.FromResult<GuideValuationAnswer?>(row is null
                ? null
                : new GuideValuationAnswer(
                    row.Id,
                    row.Key.Source,
                    row.QuotedMonth ?? row.Key.GuideMonth,
                    row.Key.Registration,
                    row.Key.Mileage,
                    row.Key.MileageUnit,
                    row.Retail,
                    row.Trade,
                    row.AnsweredAt!.Value,
                    [.. _cards.Where(card => card.Value.Answer == row.Id).Select(card => card.Key)]));
        }

        private Row RowOf(GuideValuationFetchKey key) => _rows.Single(row => Same(row.Key, key));

        private static bool Same(GuideValuationFetchKey left, GuideValuationFetchKey right) =>
            GuideValuationFetchPolicy.Canonical(left) == GuideValuationFetchPolicy.Canonical(right);

        private sealed record Row(
            Guid Id,
            GuideValuationFetchKey Key,
            string ActorSubjectId,
            string Token,
            bool Answered,
            DateTimeOffset Expires,
            decimal? Retail,
            decimal? Trade,
            DateOnly? QuotedMonth,
            int Order,
            DateTimeOffset? AnsweredAt);
    }

    private sealed class CancellingSchedule(CancellationTokenSource cts) : IScheduleGuideValuationReport
    {
        public Task ScheduleAsync(FileGuideValuationReportRequest request, CancellationToken cancellationToken)
        {
            cts.Cancel();
            throw new OperationCanceledException("Host shutting down.", cts.Token);
        }
    }

    private sealed class ThrowingSchedule : IScheduleGuideValuationReport
    {
        public Task ScheduleAsync(FileGuideValuationReportRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The report could not be scheduled.");
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class RecordingVins : IFillGlassVin
    {
        public List<(ActionActor Actor, Guid CaseId, CaseWorkSelector Work, string Vin)> Fills { get; } = [];
        public bool Matches { get; init; } = true;

        public Task<bool> FillAsync(
            ActionActor actor, Guid caseId, CaseWorkSelector work, string? vin, string registration, CancellationToken cancellationToken)
        {
            if (vin is not null) Fills.Add((actor, caseId, work, vin));
            return Task.FromResult(Matches);
        }
    }

    private sealed class StubReport(string identity) : IGuideValuationReport
    {
        public string Identity => identity;

        public Task<byte[]> FetchPdfAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class RecordingSchedule : IScheduleGuideValuationReport
    {
        public List<FileGuideValuationReportRequest> Requests { get; } = [];

        public Task ScheduleAsync(FileGuideValuationReportRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingAutomaticRequestLog : IAutomaticRequestLog
    {
        public List<(Guid CaseId, AutomaticRequestKind Kind, string StoredRegistration, string? CurrentRegistration)> RegistrationChanges { get; } = [];

        public void StoredAnswerRegistrationChanged(
            Guid caseId,
            AutomaticRequestKind kind,
            string storedRegistration,
            string? currentRegistration) =>
            RegistrationChanges.Add((caseId, kind, storedRegistration, currentRegistration));
    }

    private sealed class RecordingCaseData(
        CaseDataProjection? data = null,
        CaseDataProjection? afterTheFirstRead = null,
        CaseDataProjection? afterTheSecondRead = null,
        int? failOnRead = null,
        Exception? readFailure = null) : ICaseDataQueries
    {
        public CaseDataProjection? Current { get; set; } = data;

        public int Reads { get; private set; }

        public List<CaseWorkSelector> Selectors { get; } = [];

        public Task<CaseDataProjection?> GetAsync(Guid caseId, CaseWorkSelector work, CancellationToken cancellationToken)
        {
            Reads++;
            Selectors.Add(work);
            if (Reads == failOnRead && readFailure is not null)
            {
                return Task.FromException<CaseDataProjection?>(readFailure);
            }

            return Task.FromResult(
                Reads > 2 && afterTheSecondRead is not null ? afterTheSecondRead
                : Reads > 1 && afterTheFirstRead is not null ? afterTheFirstRead
                : Current);
        }

        public Task<IReadOnlyList<Pegasus.Core.Vehicle.MileageSourceLine>> GetMileageSourcesAsync(
            Guid caseId, CaseWorkSelector work, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Pegasus.Core.Vehicle.MileageSourceLine>>([]);
    }
}
