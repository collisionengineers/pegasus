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
    /// month, registration and mileage, so a repeated press costs nothing.
    /// </summary>
    [Fact]
    public async Task ASourceThatAnsweredIsNotAskedAgainForTheSameMonth()
    {
        var provider = new CountingProvider();
        var request = Request(ValuationSource.Glasses);
        var fetch = Fetch(
            [provider], new RecordingCaseData(Valued(request.CaseId, "KY12CAB", 69000)),
            new RecordingSchedule(), new RecordingVins());

        await fetch.ExecuteAsync(request, default);
        var refused = await Assert.ThrowsAsync<GuideValuationAlreadyFetchedException>(() =>
            fetch.ExecuteAsync(request with { OperationKey = "get-valuation-again" }, default));

        Assert.Equal(ValuationSource.Glasses, refused.ValuationSource);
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
        await Fetch(
                [provider], new RecordingCaseData(Valued(request.CaseId, "KY12CAB", 69000)),
                new RecordingSchedule(), new RecordingVins(), ledger)
            .ExecuteAsync(request, default);

        var fetch = Fetch(
            [provider], new RecordingCaseData(Valued(request.CaseId, "ky12 cab", 69000)),
            new RecordingSchedule(), new RecordingVins(), ledger);
        await Assert.ThrowsAsync<GuideValuationAlreadyFetchedException>(() =>
            fetch.ExecuteAsync(request, default));
        await Assert.ThrowsAsync<GuideValuationAlreadyFetchedException>(() =>
            fetch.ExecuteAsync(request with { GuideMonth = new DateOnly(2031, 7, 1) }, default));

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

        await fetch.ExecuteAsync(request, default);
        await Assert.ThrowsAsync<GuideValuationAlreadyFetchedException>(() =>
            fetch.ExecuteAsync(request with { GuideMonth = new DateOnly(2026, 8, 1) }, default));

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
    /// afterwards still leaves the ask used.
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

        await Assert.ThrowsAsync<GuideValuationAlreadyFetchedException>(() =>
            Fetch([provider], caseData, new RecordingSchedule(), new RecordingVins(), ledger)
                .ExecuteAsync(request, default));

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
            request.CaseId, request.Source, request.GuideMonth, "KY12CAB", 69000, null,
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
    /// A month Glass's has already answered for staff settles the automatic
    /// request unasked, as a Case that already holds the card does.
    /// </summary>
    [Fact]
    public async Task AnAutomaticRequestForAMonthAlreadyAskedIsSettledUnasked()
    {
        var caseId = Guid.NewGuid();
        var ledger = new MemoryLedger();
        var provider = new CountingProvider();
        var caseData = new RecordingCaseData(Valued(caseId, "KY12CAB", 69000));
        await Fetch([provider], caseData, new RecordingSchedule(), new RecordingVins(), ledger)
            .ExecuteAsync(Request(ValuationSource.Glasses) with { CaseId = caseId, GuideMonth = new DateOnly(2031, 5, 1) }, default);
        var store = new RecordingAutomaticStore(Open());

        var outcome = await Automatic(provider, caseData, store, ledger: ledger)
            .ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), default);

        Assert.Equal(AutomaticRequestOutcome.NotNeeded, outcome);
        Assert.Equal(1, provider.Calls);
        Assert.Empty(store.Recorded);
    }

    /// <summary>
    /// A Case's one automatic
    /// request is Get valuation run by the system for the current work and the
    /// current London month, made as the Glass's recorder; its figures are
    /// recorded as the card a Save records, with no mileage, and the request is
    /// marked asked before Glass's is asked and settled after.
    /// </summary>
    [Fact]
    public async Task AnAutomaticRequestRecordsTheGlassCardForTheCurrentMonth()
    {
        var caseId = Guid.NewGuid();
        var schedule = new RecordingSchedule();
        var store = new RecordingAutomaticStore(Open());
        var run = Automatic(
            new AnsweringProvider(ValuationSource.Glasses, new StubReport("glass-stock:1")),
            new RecordingCaseData(Valued(caseId, "KY12CAB", 69000)),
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
        Assert.Equal(new DateOnly(2031, 5, 1), card.GuideMonth);
        Assert.Equal(new DateOnly(2031, 5, 14), card.Date);
        Assert.Equal(17717m, card.RetailValue);
        Assert.Equal(15600m, card.TradeValue);
        Assert.Null(card.Mileage);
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
    /// Brego, Cazana and CAP are asked as Glass's is: the source's card
    /// for the current month, made as the source's own Automation recorder.
    /// </summary>
    [Theory]
    [InlineData("brego", AutomaticRequestKind.BregoValuation, ValuationSource.Brego, "brego-valuation")]
    [InlineData("cazana", AutomaticRequestKind.CazanaValuation, ValuationSource.Cazana, "cazana-valuation")]
    [InlineData("cap", AutomaticRequestKind.CapValuation, ValuationSource.Cap, "cap-valuation")]
    public async Task AnotherSourcesRequestRecordsItsOwnCard(
        string row, AutomaticRequestKind kind, ValuationSource source, string actorId)
    {
        Assert.False(string.IsNullOrWhiteSpace(row));
        var caseId = Guid.NewGuid();
        var store = new RecordingAutomaticStore(Open());

        var outcome = await Automatic(
                new AnsweringProvider(source, null),
                new RecordingCaseData(Valued(caseId, "KY12CAB", 69000)),
                store)
            .ExecuteAsync(new(WorkItem, caseId, kind), default);

        Assert.Equal(AutomaticRequestOutcome.Recorded, outcome);
        Assert.Equal([kind], store.TargetsRead);
        var (actor, card) = Assert.Single(store.Recorded);
        Assert.Same(AutomaticRequestPolicy.Actor(kind), actor);
        Assert.Equal(ActorKind.Automation, actor.Kind);
        Assert.Equal(actorId, actor.SubjectId);
        Assert.Equal(source, card.Source);
        Assert.Equal(new DateOnly(2031, 5, 1), card.GuideMonth);
    }

    /// <summary>
    /// A vehicle Glass's cannot value, or Glass's not answering, settles the
    /// request with nothing recorded: there is one automatic request ever, and
    /// any later valuation is staff-started.
    /// </summary>
    [Theory]
    [InlineData("age", AutomaticRequestOutcome.NotValued, GuideValuationNotValuedReason.VehicleAge)]
    [InlineData("down", AutomaticRequestOutcome.Unavailable, null)]
    public async Task AnAutomaticRequestGlassCannotAnswerIsSettledOnce(
        string answer, AutomaticRequestOutcome expected, GuideValuationNotValuedReason? reason)
    {
        var caseId = Guid.NewGuid();
        var store = new RecordingAutomaticStore(Open());
        var provider = new CountingProvider(answer == "age"
            ? new GuideValuationNotValuedException(ValuationSource.Glasses, GuideValuationNotValuedReason.VehicleAge)
            : new GuideValuationProviderUnavailableException(ValuationSource.Glasses));

        var outcome = await Automatic(provider, new RecordingCaseData(Valued(caseId, "KY12CAB", 69000)), store)
            .ExecuteAsync(new(WorkItem, caseId, AutomaticRequestKind.GlassesValuation), default);

        Assert.Equal(expected, outcome);
        Assert.Equal(1, provider.Calls);
        Assert.Empty(store.Recorded);
        Assert.Equal(["begin", $"complete:{expected}"], store.Steps);
        Assert.Equal(reason, Assert.Single(store.NotValuedReasons));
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
    /// A mileage that goes from A to B and back to A is asked again at A: only
    /// an ask that repeats the work's latest answer is refused (D8: "we need to
    /// make sure this is allowed on valuations as well when the mileage
    /// changes").
    /// </summary>
    [Fact]
    public async Task AMileageThatReturnsToAnEarlierFigureIsAskedAgain()
    {
        var ledger = new MemoryLedger();
        var provider = new CountingProvider();
        var request = Request(ValuationSource.Glasses);
        long[] mileages = [69000, 71000, 69000];
        foreach (var mileage in mileages)
        {
            await Fetch(
                    [provider], new RecordingCaseData(Valued(request.CaseId, "KY12CAB", mileage)),
                    new RecordingSchedule(), new RecordingVins(), ledger)
                .ExecuteAsync(request, default);
        }

        Assert.Equal(3, provider.Calls);
        await Assert.ThrowsAsync<GuideValuationAlreadyFetchedException>(() =>
            Fetch(
                    [provider], new RecordingCaseData(Valued(request.CaseId, "KY12CAB", 69000)),
                    new RecordingSchedule(), new RecordingVins(), ledger)
                .ExecuteAsync(request, default));
        Assert.Equal(3, provider.Calls);
    }

    /// <summary>
    /// A second work is not held to the first work's answers once it has its
    /// own: until then it inherits the Case's latest answer, so a copied card
    /// is not paid for twice; after it, A, B and back to A each ask.
    /// </summary>
    [Fact]
    public async Task ASecondWorkIsAskedAgainOnceItsMileageDiffers()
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
        await Assert.ThrowsAsync<GuideValuationAlreadyFetchedException>(() => AskAsync(audit, 69000));
        await AskAsync(audit, 71000);
        await AskAsync(audit, 69000);
        await Assert.ThrowsAsync<GuideValuationAlreadyFetchedException>(() => AskAsync(inspection, 69000));

        Assert.Equal(3, provider.Calls);
    }

    /// <summary>
    /// Each answer keeps the work, the mileage and the unit it was asked at,
    /// and the figures it gave, so a card can be tied to its ask.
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

        var answer = Assert.Single(await ledger.AnswersAsync(request.CaseId, CaseWorkSelector.Current, default));

        Assert.Equal(ValuationSource.Brego, answer.Source);
        Assert.Equal(new DateOnly(2026, 9, 1), answer.GuideMonth);
        Assert.Equal("KY12CAB", answer.Registration);
        Assert.Equal(69000, answer.Mileage);
        Assert.Equal(string.Empty, answer.MileageUnit);
        Assert.Equal(17717m, answer.RetailValue);
        Assert.Equal(15600m, answer.TradeValue);
        Assert.Empty(await ledger.AnswersAsync(request.CaseId, CaseWorkSelector.Primary, default));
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

    /// <summary>
    /// A card the fetch's own answer filled is flagged only once the work's
    /// mileage is no longer the one it was asked at; a card staff typed is not.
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
        var fetched = new CaseValuation(
            Guid.NewGuid(),
            request.CaseId,
            new ValuationDetails(
                ValuationSource.Glasses, new DateOnly(2031, 5, 14), new TimeOnly(9, 30), null, 17717m, 15600m, request.GuideMonth),
            "test",
            Now);
        var typed = fetched with { Details = fetched.Details with { RetailValue = 17000m } };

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
        RecordingSchedule? schedule = null,
        MemoryLedger? ledger = null) =>
        AutomaticRequestDoubles.Runner(
            Fetch([provider], caseData, schedule ?? new RecordingSchedule(), new RecordingVins(), ledger),
            caseData,
            store,
            Now,
            enabled);

    private static FetchGuideValuation Fetch(
        IEnumerable<IGuideValuationProvider> providers,
        ICaseDataQueries caseData,
        IScheduleGuideValuationReport schedule,
        IFillGlassVin vins,
        MemoryLedger? ledger = null) =>
        new(providers, caseData, schedule, vins, ledger ?? new MemoryLedger(), new FixedClock(Now));

    private static FetchGuideValuationRequest Request(ValuationSource source) => new(
        Guid.NewGuid(),
        3,
        Engineer,
        "get-valuation-test",
        "opaque-live-case-lease",
        source,
        new DateOnly(2026, 9, 14));

    private static CaseDataProjection Valued(Guid caseId, string registration, long mileage)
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
                new(new(mileage, CaseDataValueKind.Fact, source), null, null),
                text),
            new(date, text),
            new(new DateOnly(1970, 1, 1), text),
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
        public ValuationSource Source => source;

        public Task<GuideValuationQuote> GetAsync(GuideValuationRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new GuideValuationQuote(17717m, 15600m, request.GuideMonth, request.Mileage)
            {
                Report = report,
                Vin = vin,
            });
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
    /// The ledger's contract in memory: one live claim per work, source and
    /// month, and every answer kept, as the database holds them. A work is the
    /// key's selector, the Case's own id for the primary work.
    /// </summary>
    private sealed class MemoryLedger : IGuideValuationFetchLedger
    {
        private readonly List<Row> _rows = [];

        public IReadOnlyCollection<GuideValuationFetchKey> Answered =>
            [.. _rows.Where(row => row.Answered).Select(row => row.Key)];

        public Task<string?> TryClaimAsync(
            GuideValuationFetchKey key,
            ActionActor actor,
            DateTimeOffset nowUtc,
            DateTimeOffset claimExpiresAtUtc,
            CancellationToken cancellationToken)
        {
            var live = _rows.Find(row => !row.Answered && SameSlot(row.Key, key));
            if (live is not null)
            {
                if (live.Expires > nowUtc)
                {
                    return Task.FromResult<string?>(null);
                }

                _rows.Remove(live);
            }

            if (GuideValuationFetchPolicy.Repeats(key, WorkOf(key.CaseId, key.Work), AnswersOf(key.CaseId, null)))
            {
                return Task.FromResult<string?>(null);
            }

            var token = Guid.NewGuid().ToString("N");
            _rows.Add(new Row(key, token, false, claimExpiresAtUtc, null, null, null));
            return Task.FromResult<string?>(token);
        }

        public Task MarkAnsweredAsync(
            GuideValuationFetchKey key,
            string claimToken,
            decimal retailValue,
            decimal tradeValue,
            DateTimeOffset nowUtc,
            CancellationToken cancellationToken)
        {
            var index = _rows.FindIndex(row => row.Key == key && row.Token == claimToken && !row.Answered);
            if (index >= 0)
            {
                _rows[index] = _rows[index] with
                {
                    Answered = true,
                    Retail = retailValue,
                    Trade = tradeValue,
                    AnsweredAt = nowUtc,
                };
            }

            return Task.CompletedTask;
        }

        public Task ReleaseAsync(GuideValuationFetchKey key, string claimToken, CancellationToken cancellationToken)
        {
            _rows.RemoveAll(row => row.Key == key && row.Token == claimToken && !row.Answered);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<GuideValuationAnswer>> AnswersAsync(
            Guid caseId, CaseWorkSelector work, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<GuideValuationAnswer>>(
                [.. AnswersOf(caseId, WorkOf(caseId, work)).OrderBy(answer => answer.AnsweredAtUtc)]);

        private static bool SameSlot(GuideValuationFetchKey left, GuideValuationFetchKey right) =>
            left.CaseId == right.CaseId
            && left.Work == right.Work
            && left.Source == right.Source
            && left.GuideMonth == right.GuideMonth;

        private static readonly Guid CurrentWork = new("c0c0c0c0-0000-0000-0000-000000000001");

        private static Guid WorkOf(Guid caseId, CaseWorkSelector work) =>
            work == CaseWorkSelector.Primary ? caseId : CurrentWork;

        private List<GuideValuationAnswer> AnswersOf(Guid caseId, Guid? workId) =>
            [
                .. _rows
                    .Where(row => row.Answered && row.Key.CaseId == caseId
                        && (workId is null || WorkOf(caseId, row.Key.Work) == workId))
                    .Select(row => new GuideValuationAnswer(
                        WorkOf(caseId, row.Key.Work),
                        row.Key.Source,
                        row.Key.GuideMonth,
                        row.Key.Registration,
                        row.Key.Mileage,
                        row.Key.MileageUnit,
                        row.Retail,
                        row.Trade,
                        row.AnsweredAt!.Value)),
            ];

        private sealed record Row(
            GuideValuationFetchKey Key,
            string Token,
            bool Answered,
            DateTimeOffset Expires,
            decimal? Retail,
            decimal? Trade,
            DateTimeOffset? AnsweredAt);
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

        public Task FillAsync(
            ActionActor actor, Guid caseId, CaseWorkSelector work, string vin, CancellationToken cancellationToken)
        {
            Fills.Add((actor, caseId, work, vin));
            return Task.CompletedTask;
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

    private sealed class RecordingCaseData(CaseDataProjection? data = null) : ICaseDataQueries
    {
        public int Reads { get; private set; }

        public Task<CaseDataProjection?> GetAsync(Guid caseId, CaseWorkSelector work, CancellationToken cancellationToken)
        {
            Reads++;
            return Task.FromResult(data);
        }
    }
}
