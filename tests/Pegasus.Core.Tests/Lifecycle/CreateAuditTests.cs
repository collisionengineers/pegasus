using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Custody;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Tests.Lifecycle;

public sealed class CreateAuditTests
{
    private static readonly Guid CaseId = Guid.Parse("0f3c5a2e-8d71-4b6a-9e04-6a1d2c3b4e51");
    private static readonly Guid EngineerId = Guid.Parse("7a4b1c9d-2e3f-4a5b-8c6d-9e0f1a2b3c4d");
    private static readonly Guid CustodyWorkId = Guid.Parse("c2d3e4f5-a6b7-4c8d-9e0f-1a2b3c4d5e6f");
    private static readonly ActionActor Staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
    private static readonly DateTimeOffset Now = new(2026, 9, 24, 10, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Create audit is allowed in every working state, whether or not the
    /// Inspection report has been sent (operator, 1 October 2026).
    /// </summary>
    [Theory]
    [InlineData(CaseLifecycleState.NotReady)]
    [InlineData(CaseLifecycleState.Review)]
    [InlineData(CaseLifecycleState.ReportPreparation)]
    [InlineData(CaseLifecycleState.ReportSent)]
    public void CreateAuditIsAllowedInEveryWorkingState(CaseLifecycleState state)
    {
        Assert.Null(AuditPolicy.Refusal(CaseType.InspectionAndAudit, Workflow(state), PrimaryOnly()));
        Assert.Null(AuditPolicy.Refusal(CaseType.InspectionAndAudit, Workflow(state), works: null));
        Assert.Null(AuditPolicy.Refusal(CaseType.InspectionAndAudit, Workflow(state, sent: false), PrimaryOnly()));
        Assert.Null(AuditPolicy.Refusal(CaseType.Audit, Workflow(state), PrimaryOnly()));
        Assert.Null(AuditPolicy.Refusal(CaseType.Audit, Workflow(state, sent: false), PrimaryOnly()));
    }

    /// <summary>
    /// The Audit's copy leaves open what the Inspection's outcome names.
    /// </summary>
    [Theory]
    [InlineData("total_loss", true, true, false)]
    [InlineData("repairable", false, false, true)]
    [InlineData("cash_in_lieu", false, false, true)]
    [InlineData("contract_repair", false, false, true)]
    [InlineData(null, false, false, false)]
    [InlineData("unknown", false, false, false)]
    public void TheInspectionsOutcomeDecidesWhatTheAuditStartsWithout(
        string? outcome,
        bool openValuation,
        bool clearSalvageValue,
        bool openRepairSpec)
    {
        Assert.Equal(
            new AuditStartingResets(openValuation, clearSalvageValue, openRepairSpec),
            AuditPolicy.ResetsFor(outcome));
    }

    [Fact]
    public void ATotalLossOpensTheThreeValuesAndTheSalvageValueOnly()
    {
        Assert.Equal(
            new[]
            {
                AssessmentVocabulary.SalvageValue,
                AssessmentVocabulary.ValueEngineer,
                AssessmentVocabulary.ValueRetail,
                AssessmentVocabulary.ValueTrade
            },
            AuditPolicy.OpenedFieldPaths(AuditPolicy.ResetsFor("total_loss")).Order(StringComparer.Ordinal));
        Assert.Empty(AuditPolicy.OpenedFieldPaths(AuditPolicy.ResetsFor("repairable")));
    }

    [Theory]
    [InlineData(CaseLifecycleState.NotReady, false, true, false, true)]
    [InlineData(CaseLifecycleState.Review, false, true, false, true)]
    [InlineData(CaseLifecycleState.ReportPreparation, false, true, false, true)]
    [InlineData(CaseLifecycleState.ReportPreparation, false, false, false, false)]
    [InlineData(CaseLifecycleState.ReportPreparation, false, true, true, false)]
    [InlineData(CaseLifecycleState.ReportPreparation, true, true, false, false)]
    [InlineData(CaseLifecycleState.ReportSent, false, true, false, false)]
    [InlineData(CaseLifecycleState.Held, false, true, false, false)]
    [InlineData(CaseLifecycleState.CreatedInError, false, true, false, false)]
    public void UndoNeedsAnOpenUnsentAuditOutsideHeld(
        CaseLifecycleState state, bool archived, bool paired, bool sending, bool expected)
    {
        Assert.Equal(expected, AuditPolicy.CanUndo(state, archived, paired, sending));
    }

    [Theory]
    [InlineData(CaseLifecycleState.ReportSent, true, CaseLifecycleState.ReportSent)]
    [InlineData(CaseLifecycleState.ReportSent, false, CaseLifecycleState.ReportPreparation)]
    [InlineData(CaseLifecycleState.ReportPreparation, true, CaseLifecycleState.ReportSent)]
    [InlineData(CaseLifecycleState.Review, false, CaseLifecycleState.Review)]
    [InlineData(CaseLifecycleState.NotReady, false, CaseLifecycleState.NotReady)]
    public void UndoRestoresTheStandingPrimaryReport(
        CaseLifecycleState previous, bool sent, CaseLifecycleState restored) =>
        Assert.Equal(restored, AuditPolicy.RestoredState(previous, sent));

    [Fact]
    public void AHeldCaseIsRefused()
    {
        Assert.Equal(
            AuditRefusal.Held,
            AuditPolicy.Refusal(CaseType.InspectionAndAudit, Workflow(CaseLifecycleState.Held), PrimaryOnly()));
    }

    [Theory]
    [InlineData(CaseLifecycleState.PrincipalCancelled)]
    [InlineData(CaseLifecycleState.CollisionEngineersRejected)]
    [InlineData(CaseLifecycleState.SourceEmailUnlinked)]
    public void AClosedDispositionIsRefused(CaseLifecycleState state)
    {
        Assert.Equal(
            AuditRefusal.Closed,
            AuditPolicy.Refusal(CaseType.InspectionAndAudit, Workflow(state), PrimaryOnly()));
    }

    [Fact]
    public void EachOtherPreconditionHasItsOwnRefusal()
    {
        Assert.Equal(
            AuditRefusal.NotInspectionAndAudit,
            AuditPolicy.Refusal(CaseType.Inspection, Workflow(CaseLifecycleState.ReportSent), PrimaryOnly()));
        Assert.Equal(
            AuditRefusal.NotInspectionAndAudit,
            AuditPolicy.Refusal(CaseType.Triage, Workflow(CaseLifecycleState.ReportSent), PrimaryOnly()));
        Assert.Null(
            AuditPolicy.Refusal(CaseType.Audit, Workflow(CaseLifecycleState.ReportSent), PrimaryOnly()));
        Assert.Equal(
            AuditRefusal.GarageAudit,
            AuditPolicy.Refusal(
                CaseType.Audit,
                Workflow(CaseLifecycleState.ReportSent, auditWorkflow: AuditWorkflowKind.GarageAuthorisationAndInvoice),
                PrimaryOnly()));
        Assert.Equal(
            AuditRefusal.CreatedInError,
            AuditPolicy.Refusal(
                CaseType.InspectionAndAudit, Workflow(CaseLifecycleState.CreatedInError), PrimaryOnly()));
        Assert.Equal(
            AuditRefusal.Archived,
            AuditPolicy.Refusal(
                CaseType.InspectionAndAudit,
                Workflow(CaseLifecycleState.ReportSent, archived: true),
                PrimaryOnly()));
        Assert.Equal(
            AuditRefusal.AuditAlreadyExists,
            AuditPolicy.Refusal(
                CaseType.InspectionAndAudit, Workflow(CaseLifecycleState.ReportPreparation), WithAudit()));
        Assert.Equal(
            AuditRefusal.NoAssignedEngineer,
            AuditPolicy.Refusal(
                CaseType.InspectionAndAudit,
                Workflow(CaseLifecycleState.ReportSent, assigned: false),
                PrimaryOnly()));
    }

    [Theory]
    [InlineData(AuditRefusal.NotInspectionAndAudit, "Only an Inspection + Audit or Audit case can have an audit created from it.")]
    [InlineData(AuditRefusal.GarageAudit, "A garage audit cannot have an audit created from it.")]
    [InlineData(AuditRefusal.CreatedInError, "A case recorded as created in error cannot have an audit created from it.")]
    [InlineData(AuditRefusal.Archived, "An archived case cannot have an audit created from it.")]
    [InlineData(AuditRefusal.AuditAlreadyExists, "This case already has its audit.")]
    [InlineData(AuditRefusal.Held, "A held case cannot have an audit created from it.")]
    [InlineData(AuditRefusal.Closed, "A closed case cannot have an audit created from it.")]
    [InlineData(AuditRefusal.NoAssignedEngineer, "Report preparation requires an assigned Engineer.")]
    public void EachRefusalReadsItsApprovedMessage(AuditRefusal refusal, string message)
    {
        Assert.Equal(message, AuditPolicy.Message(refusal));
        var exception = new AuditCreationException(CaseId, refusal);
        Assert.Equal(message, exception.Message);
        Assert.Equal(CaseId, exception.CaseId);
        Assert.Equal(refusal, exception.Refusal);
    }

    /// <summary>
    /// An Unassigned Case is refused its Audit and its report in one sentence
    /// (operator, 15 October 2026, #1213 ruling 3: an Engineer must take it first).
    /// </summary>
    [Fact]
    public void TheNoEngineerRefusalIsTheReportBlockersSentence()
    {
        Assert.Equal(
            CaseLifecycleRules.AssignedEngineerRequired,
            AuditPolicy.Message(AuditRefusal.NoAssignedEngineer));
        Assert.Equal(
            CaseLifecycleRules.AssignedEngineerRequired,
            Pegasus.Core.Reports.CaseReportReadiness.AssignedEngineerMissing.WhyOutstanding);
    }

    [Fact]
    public void TheHistoryLineNamesTheAuditReferenceAndTheActor()
    {
        Assert.Equal("Audit a.QDOS26214 created by A Mercer", AuditPolicy.HistoryLine("a.QDOS26214", "A Mercer"));
    }

    /// <summary>
    /// The Case is read once, by the store under its lock, which applies
    /// <see cref="AuditPolicy"/> and the Engineer's eligibility to it and answers
    /// a replay from its record: the use case reads nothing of its own
    /// (eff-07-l, register A3-06).
    /// </summary>
    [Fact]
    public async Task CreateAuditPassesTheTrimmedRequestToTheStoreAndPublishesTheFolderWork()
    {
        var store = new RecordingStore();
        var publisher = new RecordingPublisher();
        var sut = new CreateAudit(store, publisher, ReportActs());

        var result = await sut.ExecuteAsync(Request() with { OperationKey = "  create-audit-1  " }, default);

        var request = Assert.Single(store.Requests);
        Assert.Equal("create-audit-1", request.OperationKey);
        Assert.Equal("lease-token", request.EditLeaseToken);
        Assert.Equal("a.QDOS26214", result.AuditReference);
        Assert.False(result.IsReplay);
        Assert.Equal(CustodyWorkId, Assert.Single(publisher.Published));
    }

    [Fact]
    public async Task AReplayIsAnsweredByTheStoreWithoutPublishing()
    {
        var store = new RecordingStore { Replay = true };
        var publisher = new RecordingPublisher();
        var sut = new CreateAudit(store, publisher, ReportActs());

        var result = await sut.ExecuteAsync(Request(), default);

        Assert.True(result.IsReplay);
        Assert.Single(store.Requests);
        Assert.Empty(publisher.Published);
    }

    [Fact]
    public async Task AReplacementPressUsesStableWorkKeysAndTheIssuedLease()
    {
        var store = new RecordingStore { Intent = AuditPrimaryReportIntent.Replace, IssuedToken = "next-token" };
        var publisher = new RecordingPublisher();
        var generator = new RecordingReportGenerator();
        var acts = new CaseReportActs(new NoAssessmentAccess(), new NoDispatchFacts(), TimeProvider.System, generator);
        var result = await new CreateAudit(store, publisher, acts).ExecuteAsync(Request(), default);

        var report = Assert.Single(generator.Requests);
        Assert.Single(publisher.Published);
        Assert.Equal(CaseWorkSelector.Primary, report.Work);
        Assert.Equal(5, report.ExpectedCaseVersion);
        Assert.Equal("next-token", report.LeaseToken);
        Assert.Equal(AuditReplacementKeys.For(result.AuditWorkId, CaseReportArtifactKind.AssessmentReport), report.OperationKey);
        Assert.True(Guid.TryParseExact(report.OperationKey, "N", out _));
        Assert.NotEqual(report.OperationKey, AuditReplacementKeys.For(result.AuditWorkId, CaseReportArtifactKind.FeeNote));
        Assert.NotEqual(report.OperationKey, AuditReplacementKeys.For(Guid.NewGuid(), CaseReportArtifactKind.AssessmentReport));
        Assert.Equal(AuditPrimaryReportObservation.NotMade, result.Observed);
        Assert.Equal(CaseReportGenerationOutcome.NotReady, Assert.Single(result.ReplacementDocuments).Outcome);
    }

    [Fact]
    public async Task AReplacementReplayDoesNotPressAgain()
    {
        var store = new RecordingStore { Replay = true, Intent = AuditPrimaryReportIntent.Replace };
        var generator = new RecordingReportGenerator();
        var acts = new CaseReportActs(new NoAssessmentAccess(), new NoDispatchFacts(), TimeProvider.System, generator);
        var result = await new CreateAudit(store, new RecordingPublisher(), acts).ExecuteAsync(Request(), default);
        Assert.True(result.IsReplay);
        Assert.Empty(generator.Requests);
    }

    [Fact]
    public async Task AReplacementPressUsesTheCommittedVersionAfterSystemWorkAdvancedTheCase()
    {
        var store = new RecordingStore { Intent = AuditPrimaryReportIntent.Replace, CommittedVersion = 7 };
        var generator = new RecordingReportGenerator();
        var acts = new CaseReportActs(new NoAssessmentAccess(), new NoDispatchFacts(), TimeProvider.System, generator);
        await new CreateAudit(store, new RecordingPublisher(), acts).ExecuteAsync(Request(), default);
        Assert.Equal(7, Assert.Single(generator.Requests).ExpectedCaseVersion);
    }

    [Fact]
    public async Task AFailedReportPressStillReturnsTheCreatedAudit()
    {
        var store = new RecordingStore { Intent = AuditPrimaryReportIntent.Replace };
        var generator = new RecordingReportGenerator { Failure = new IOException("fixture failure") };
        var publisher = new RecordingPublisher();
        var acts = new CaseReportActs(new NoAssessmentAccess(), new NoDispatchFacts(), TimeProvider.System, generator);
        var result = await new CreateAudit(store, publisher, acts).ExecuteAsync(Request(), default);
        Assert.Equal(AuditPrimaryReportIntent.Replace, result.Intent);
        Assert.Equal(AuditPrimaryReportObservation.Failed, result.Observed);
        Assert.IsType<IOException>(Assert.Single(result.ReplacementDocuments).Failure);
        Assert.Single(publisher.Published);
    }

    [Theory]
    [InlineData(AuditPrimaryReportIntent.Replace, false, 1)]
    [InlineData(AuditPrimaryReportIntent.Replace, true, 0)]
    [InlineData(AuditPrimaryReportIntent.Stale, false, 0)]
    [InlineData(AuditPrimaryReportIntent.None, false, 0)]
    public async Task UndoPressesItsOwnReplacementOnce(AuditPrimaryReportIntent intent, bool replay, int presses)
    {
        var auditId = Guid.NewGuid();
        var store = new RecordingUndoStore { Intent = intent, Replay = replay };
        var generator = new RecordingReportGenerator();
        var acts = new CaseReportActs(new NoAssessmentAccess(), new NoDispatchFacts(), TimeProvider.System, generator);
        var result = await new UndoAudit(store, acts).ExecuteAsync(UndoRequest(auditId), default);

        Assert.Equal(intent, result.Intent);
        Assert.Equal(presses, generator.Requests.Count);
        Assert.Equal("Created in error", Assert.Single(store.Requests).Reason);
        if (presses == 0)
        {
            return;
        }

        var report = generator.Requests[0];
        Assert.Equal(CaseWorkSelector.Primary, report.Work);
        Assert.Equal(9, report.ExpectedCaseVersion);
        Assert.Equal("next-token", report.LeaseToken);
        Assert.Equal(AuditReplacementKeys.ForUndo(auditId, CaseReportArtifactKind.AssessmentReport), report.OperationKey);
        Assert.NotEqual(AuditReplacementKeys.For(auditId, CaseReportArtifactKind.AssessmentReport), report.OperationKey);
        Assert.Equal(CaseReportGenerationOutcome.NotReady, Assert.Single(result.ReplacementDocuments).Outcome);
    }

    [Fact]
    public async Task AFailedReportPressStillReturnsTheUndoneAudit()
    {
        var store = new RecordingUndoStore { Intent = AuditPrimaryReportIntent.Replace };
        var generator = new RecordingReportGenerator { Failure = new IOException("fixture failure") };
        var acts = new CaseReportActs(new NoAssessmentAccess(), new NoDispatchFacts(), TimeProvider.System, generator);
        var result = await new UndoAudit(store, acts).ExecuteAsync(UndoRequest(Guid.NewGuid()), default);
        Assert.Equal(CaseLifecycleState.ReportPreparation, result.State);
        Assert.Equal(AuditPrimaryReportObservation.Failed, result.Observed);
        Assert.IsType<IOException>(Assert.Single(result.ReplacementDocuments).Failure);
    }

    /// <summary>Undo writes its result to history, which must never hold a live edit token.</summary>
    [Fact]
    public void TheCommittedResultKeepsItsDecisionAndNoSessionToken()
    {
        var result = new UndoAuditResult(CaseId, Guid.NewGuid(), "a.QDOS26214", CaseLifecycleState.Review, false)
        {
            Intent = AuditPrimaryReportIntent.Replace, CommittedVersion = 9,
            IssuedSessionToken = "issued-token", RetainedSessionToken = "retained-token"
        };
        var json = System.Text.Json.JsonSerializer.Serialize(result);
        Assert.DoesNotContain("-token", json, StringComparison.Ordinal);
        var read = System.Text.Json.JsonSerializer.Deserialize<UndoAuditResult>(json)!;
        Assert.Equal(
            (result.AuditWorkId, result.State, result.Intent, result.CommittedVersion, false),
            (read.AuditWorkId, read.State, read.Intent, read.CommittedVersion, read.IsReplay));
    }

    private static UndoAuditRequest UndoRequest(Guid auditId) =>
        new(CaseId, 4, Staff, "undo-audit", " Created in error ", "lease-token", auditId, RendersReplacement: true);

    private sealed class RecordingUndoStore : IUndoAuditStore
    {
        public List<UndoAuditRequest> Requests { get; } = [];
        public AuditPrimaryReportIntent Intent { get; init; }
        public bool Replay { get; init; }

        public Task<UndoAuditResult> UndoAsync(UndoAuditRequest request, CancellationToken cancellationToken)
        {
            // A failed press reads the committed act back: one request to assert on.
            if (Requests.Count == 0)
            {
                Requests.Add(request);
            }
            return Task.FromResult(new UndoAuditResult(
                request.CaseId, request.AuditWorkId, "a.QDOS26214", CaseLifecycleState.ReportPreparation, Replay)
            {
                Intent = Intent, IssuedSessionToken = "next-token", CommittedVersion = 9
            });
        }
    }

    [Fact]
    public async Task OnlyAnActorAllowedCaseworkMayCreateAnAudit()
    {
        var store = new RecordingStore();
        var sut = new CreateAudit(store, new RecordingPublisher(), ReportActs());

        await Assert.ThrowsAsync<StaffAuthorizationException>(() => sut.ExecuteAsync(
            Request() with { Actor = ActionActor.SystemWorker("worker") },
            default));
        Assert.Empty(store.Requests);
    }

    [Fact]
    public async Task AnOperationKeyAndAnEditLeaseAreRequired()
    {
        var sut = new CreateAudit(new RecordingStore(), new RecordingPublisher(), ReportActs());

        await Assert.ThrowsAsync<ArgumentException>(() => sut.ExecuteAsync(Request() with { OperationKey = " " }, default));
        await Assert.ThrowsAsync<ArgumentException>(() => sut.ExecuteAsync(Request() with { EditLeaseToken = "" }, default));
    }

    /// <summary>The rule the store asks of the facts it read is the one the Case page asks of the Case.</summary>
    [Fact]
    public void TheFactsFormOfTheRuleKeepsTheOrderOfTheRecordForm()
    {
        Assert.Equal(
            AuditRefusal.CreatedInError,
            AuditPolicy.Refusal(CaseType.InspectionAndAudit, CaseLifecycleState.CreatedInError, true, true, false));
        Assert.Equal(
            AuditRefusal.Archived,
            AuditPolicy.Refusal(CaseType.InspectionAndAudit, CaseLifecycleState.ReportSent, true, true, false));
        Assert.Equal(
            AuditRefusal.AuditAlreadyExists,
            AuditPolicy.Refusal(CaseType.InspectionAndAudit, CaseLifecycleState.Held, false, true, false));
        Assert.Equal(
            AuditRefusal.Held,
            AuditPolicy.Refusal(CaseType.InspectionAndAudit, CaseLifecycleState.Held, false, false, false));
        Assert.Equal(
            AuditRefusal.NoAssignedEngineer,
            AuditPolicy.Refusal(CaseType.InspectionAndAudit, CaseLifecycleState.ReportSent, false, false, false));
        Assert.Null(
            AuditPolicy.Refusal(CaseType.InspectionAndAudit, CaseLifecycleState.ReportSent, false, false, true));
    }

    /// <summary>
    /// A Claim Source's Audit reports setting withholds the Audit after every
    /// other refusal: Never on any outcome, "Do not produce an audit on Total
    /// loss" only on a total loss, and Allow never.
    /// </summary>
    [Theory]
    [InlineData(ClaimSourceAuditReports.Never, false, true)]
    [InlineData(ClaimSourceAuditReports.Never, true, true)]
    [InlineData(ClaimSourceAuditReports.NotOnTotalLoss, true, true)]
    [InlineData(ClaimSourceAuditReports.NotOnTotalLoss, false, false)]
    [InlineData(ClaimSourceAuditReports.Allow, true, false)]
    public void AClaimSourceRuleWithholdsTheAuditOnlyWhereItsSettingSaysSo(
        ClaimSourceAuditReports setting, bool totalLoss, bool withheld)
    {
        var limit = new CaseAuditLimit("Alder Direct", setting, totalLoss);

        AuditRefusal? expected = withheld ? AuditRefusal.ClaimSourceLimit : null;

        Assert.Equal(withheld, limit.Withholds);
        Assert.Equal(
            expected,
            AuditPolicy.Refusal(
                CaseType.InspectionAndAudit, CaseLifecycleState.ReportPreparation, false, false, true, limit));
        Assert.Equal(
            expected,
            AuditPolicy.Refusal(CaseType.InspectionAndAudit, Workflow(CaseLifecycleState.ReportPreparation), PrimaryOnly(), limit));
    }

    /// <summary>The rule never replaces a refusal the Case's own state gives, and names the rule it applies.</summary>
    [Fact]
    public void AClaimSourceRuleIsAskedAfterEveryOtherRefusalAndNamesItself()
    {
        var never = new CaseAuditLimit("Alder Direct", ClaimSourceAuditReports.Never, false);
        var totalLoss = new CaseAuditLimit("Bracken Brokers", ClaimSourceAuditReports.NotOnTotalLoss, true);

        Assert.Equal(
            AuditRefusal.Held,
            AuditPolicy.Refusal(CaseType.InspectionAndAudit, CaseLifecycleState.Held, false, false, true, never));
        Assert.Equal(
            AuditRefusal.NoAssignedEngineer,
            AuditPolicy.Refusal(CaseType.InspectionAndAudit, CaseLifecycleState.ReportPreparation, false, false, false, never));
        Assert.Equal(
            AuditRefusal.NotInspectionAndAudit,
            AuditPolicy.Refusal(CaseType.Inspection, CaseLifecycleState.ReportPreparation, false, false, true, never));
        Assert.Equal(
            AuditRefusal.GarageAudit,
            AuditPolicy.Refusal(
                CaseType.Audit,
                CaseLifecycleState.ReportPreparation,
                false,
                false,
                true,
                never,
                AuditWorkflowKind.GarageAuthorisationAndInvoice));
        // Claim Source limits apply only to Inspection + Audit Cases, never to standalone Audits.
        Assert.Null(
            AuditPolicy.Refusal(CaseType.Audit, CaseLifecycleState.ReportPreparation, false, false, true, never));
        Assert.Equal("Audit not produced — Alder Direct rule (no audit on any Case).", never.Notice);
        Assert.Equal("Audit not produced — Bracken Brokers rule (no audit on Total loss).", totalLoss.Notice);
        Assert.Equal(totalLoss.Notice, new AuditCreationException(CaseId, AuditRefusal.ClaimSourceLimit, totalLoss).Message);
        Assert.Throws<ArgumentNullException>(() => AuditPolicy.Message(AuditRefusal.ClaimSourceLimit));
    }

    [Fact]
    public void ForThirdPartyInsurerReturnsHastingsNeverLimitAndIgnoresOtherValues()
    {
        var limit = CaseAuditLimit.ForThirdPartyInsurer(ThirdPartyInsurers.Hastings);

        Assert.Equal(
            new CaseAuditLimit(ThirdPartyInsurers.Hastings, ClaimSourceAuditReports.Never, TotalLoss: false),
            limit);
        Assert.True(limit!.Withholds);
        Assert.Equal(
            "Audit not produced — Hastings rule (no audit on any Case).",
            limit.Notice);
        Assert.Null(CaseAuditLimit.ForThirdPartyInsurer(null));
        Assert.Null(CaseAuditLimit.ForThirdPartyInsurer(string.Empty));
        Assert.Null(CaseAuditLimit.ForThirdPartyInsurer("Advantage Insurance Company LTD"));
        Assert.Null(CaseAuditLimit.ForThirdPartyInsurer("Hastings Direct"));

        Assert.Equal(
            AuditRefusal.ClaimSourceLimit,
            AuditPolicy.Refusal(
                CaseType.InspectionAndAudit,
                CaseLifecycleState.ReportPreparation,
                archived: false,
                hasAudit: false,
                hasAssignedEngineer: true,
                limit));
        Assert.Equal(
            AuditRefusal.Held,
            AuditPolicy.Refusal(
                CaseType.InspectionAndAudit,
                CaseLifecycleState.Held,
                archived: false,
                hasAudit: false,
                hasAssignedEngineer: true,
                limit));
        Assert.Equal(
            AuditRefusal.NoAssignedEngineer,
            AuditPolicy.Refusal(
                CaseType.InspectionAndAudit,
                CaseLifecycleState.ReportPreparation,
                archived: false,
                hasAudit: false,
                hasAssignedEngineer: false,
                limit));
        Assert.Null(AuditPolicy.Refusal(
            CaseType.Audit,
            CaseLifecycleState.ReportPreparation,
            archived: false,
            hasAudit: false,
            hasAssignedEngineer: true,
            limit));
    }

    [Theory]
    [InlineData("pch-audit-orig-tl", CaseType.Audit, "PCH", "total_loss", null, true)]
    [InlineData("pch-audit-ce-tl", CaseType.Audit, "PCH", "repairable", "total_loss", true)]
    [InlineData("pch-audit-only-ce-tl", CaseType.Audit, "PCH", null, "total_loss", true)]
    [InlineData("pch-audit-repairable", CaseType.Audit, "PCH", "repairable", "repairable", false)]
    [InlineData("pch-audit-open", CaseType.Audit, "PCH", null, null, false)]
    [InlineData("pch-ia-ce-tl", CaseType.InspectionAndAudit, "PCH", null, "total_loss", false)]
    [InlineData("pch-ia-orig-tl-only", CaseType.InspectionAndAudit, "PCH", "total_loss", "repairable", false)]
    [InlineData("pch-ia-repairable", CaseType.InspectionAndAudit, "PCH", null, "repairable", false)]
    [InlineData("pch-inspection-tl", CaseType.Inspection, "PCH", null, "total_loss", false)]
    [InlineData("qdos-audit-tl", CaseType.Audit, "QDOS", "total_loss", "total_loss", false)]
    [InlineData("qdos-ia-tl", CaseType.InspectionAndAudit, "QDOS", null, "total_loss", false)]
    public void AuditStepRuleFollowsPchStandaloneAuditTotalLossRules(
        string scenario,
        CaseType caseType,
        string principalCode,
        string? primaryOriginalReportOutcome,
        string? primaryAssessmentOutcome,
        bool expected)
    {
        Assert.NotEmpty(scenario);
        var actual = AuditPolicy.TakesAuditStep(
            caseType,
            CaseLifecycleState.ReportPreparation,
            archived: false,
            hasAudit: false,
            hasAssignedEngineer: true,
            AuditWorkflowKind.OriginalEngineerReport,
            principalCode,
            primaryOriginalReportOutcome,
            primaryAssessmentOutcome);
        Assert.Equal(expected, actual);

        var workflow = Workflow(CaseLifecycleState.ReportPreparation, principalCode: principalCode);
        var frame = new CaseSectionFrame(
            new CaseSearchItem(
                CaseId, workflow.Identity.Reference, null, caseType, principalCode,
                CaseLifecycleState.ReportPreparation, EngineerId, null, null, null, Now, "Email", Now),
            workflow,
            ActiveEditLease: null,
            Works: PrimaryOnly())
        {
            PrimaryOriginalReportOutcome = primaryOriginalReportOutcome,
            PrimaryAssessmentOutcome = primaryAssessmentOutcome
        };
        Assert.Equal(expected, AuditPolicy.TakesAuditStep(frame));
    }

    [Fact]
    public void AuditStepRuleStopsWhenPairedOrRefused()
    {
        var never = new CaseAuditLimit("Hastings Insurance", ClaimSourceAuditReports.Never, false);
        Assert.False(AuditPolicy.TakesAuditStep(
            CaseType.Audit, CaseLifecycleState.ReportPreparation, false, hasAudit: true, true,
            AuditWorkflowKind.OriginalEngineerReport, "PCH", "total_loss", "total_loss"));
        Assert.False(AuditPolicy.TakesAuditStep(
            CaseType.Audit, CaseLifecycleState.ReportPreparation, false, false, true,
            AuditWorkflowKind.GarageAuthorisationAndInvoice, "PCH", "total_loss", "total_loss"));
        Assert.False(AuditPolicy.TakesAuditStep(
            CaseType.Audit, CaseLifecycleState.Held, false, false, true,
            AuditWorkflowKind.OriginalEngineerReport, "PCH", "total_loss", "total_loss"));
        Assert.False(AuditPolicy.TakesAuditStep(
            CaseType.Audit, CaseLifecycleState.ReportPreparation, false, false, hasAssignedEngineer: false,
            AuditWorkflowKind.OriginalEngineerReport, "PCH", "total_loss", "total_loss"));
        // Claim Source limits apply only to Inspection + Audit Cases, so standalone Audits still take the audit step.
        Assert.True(AuditPolicy.TakesAuditStep(
            CaseType.Audit, CaseLifecycleState.ReportPreparation, false, false, true,
            AuditWorkflowKind.OriginalEngineerReport, "PCH", "total_loss", null, never));
    }

    [Theory]
    [InlineData("allow", ClaimSourceAuditReports.Allow)]
    [InlineData("total_loss", ClaimSourceAuditReports.NotOnTotalLoss)]
    [InlineData("never", ClaimSourceAuditReports.Never)]
    public void TheAuditReportsSettingKeepsItsStoredCodes(string code, ClaimSourceAuditReports setting)
    {
        Assert.Equal(setting, ClaimSourceAuditReportsPolicy.Parse(code));
        Assert.Equal(code, ClaimSourceAuditReportsPolicy.ToCode(setting));
        Assert.True(ClaimSourceAuditReportsPolicy.IsKnown(code));
        Assert.False(ClaimSourceAuditReportsPolicy.IsKnown("sometimes"));
        Assert.Throws<InvalidDataException>(() => ClaimSourceAuditReportsPolicy.Parse("sometimes"));
    }

    /// <summary>
    /// The one eligibility refusal Create audit, Start, Assign and Return to Engineer
    /// ask of the Engineer account the store read: both branches, in their exact words.
    /// </summary>
    [Theory]
    [InlineData(false, false, "The assigned staff account does not exist.")]
    [InlineData(true, false, "The assigned staff account is disabled.")]
    public void AnIneligibleEngineerIsRefusedInTheWordsReturnToEngineerAlwaysUsed(
        bool accountExists,
        bool isEnabled,
        string message)
    {
        var exception = Assert.Throws<InvalidOperationException>(
            () => CaseEngineerEligibilityPolicy.Require(new CaseEngineerEligibility(accountExists, isEnabled)));

        Assert.Equal(message, exception.Message);
        CaseEngineerEligibilityPolicy.Require(new CaseEngineerEligibility(true, true));
    }

    private static CreateAuditRequest Request() => new(CaseId, 4, Staff, "create-audit-1", "lease-token");

    private static CaseReportActs ReportActs() => new(new NoAssessmentAccess(), new NoDispatchFacts(),
        TimeProvider.System, new NoReportGenerator());

    private sealed class NoAssessmentAccess : IGetAssessmentAccess
    {
        public Task<AssessmentAccessState?> ExecuteAsync(GetAssessmentAccessQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult<AssessmentAccessState?>(null);
    }

    private sealed class NoDispatchFacts : IReportRecipientSuggestionQueries
    {
        public Task<ReportDispatchFacts?> GetAsync(Guid caseId, CaseWorkSelector work, CancellationToken cancellationToken) =>
            Task.FromResult<ReportDispatchFacts?>(null);
    }

    private sealed class NoReportGenerator : IGenerateCaseReport
    {
        public Task<CaseReportGenerationResult> ExecuteAsync(GenerateCaseReportRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new CaseReportGenerationResult(CaseReportGenerationOutcome.NotFound, null, []));
    }

    private sealed class RecordingReportGenerator : IGenerateCaseReport
    {
        public List<GenerateCaseReportRequest> Requests { get; } = [];
        public Exception? Failure { get; init; }
        public Task<CaseReportGenerationResult> ExecuteAsync(GenerateCaseReportRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (Failure is not null) throw Failure;
            return Task.FromResult(new CaseReportGenerationResult(CaseReportGenerationOutcome.NotReady, null, []));
        }
    }

    private static CaseWorkSet PrimaryOnly() => new(new CaseWork(CaseId, CaseId, CaseWorkKind.Primary, Now), null);

    private static CaseWorkSet WithAudit() => new(
        new CaseWork(CaseId, CaseId, CaseWorkKind.Primary, Now),
        new CaseWork(Guid.NewGuid(), CaseId, CaseWorkKind.Audit, Now.AddDays(1)));

    private static CaseWorkflowRecord Workflow(
        CaseLifecycleState state,
        bool sent = true,
        bool archived = false,
        bool assigned = true,
        AuditWorkflowKind auditWorkflow = AuditWorkflowKind.OriginalEngineerReport,
        string principalCode = "QDOS")
    {
        var identity = new CaseIdentity(CaseId, principalCode, 2026, 214, $"{principalCode}26214");
        return new CaseWorkflowRecord(
            CaseId,
            identity,
            state,
            assigned ? EngineerId : null,
            null,
            sent ? SentEvidence() : null,
            null,
            null,
            null,
            null,
            4)
        {
            Archive = archived ? new CaseArchive(Now, Staff, "Archived") : null,
            AuditWorkflow = auditWorkflow
        };
    }

    private static ApprovedMailboxReportSentEvidence SentEvidence() => new(
        Guid.Parse("3e4f5a6b-7c8d-4e9f-a0b1-c2d3e4f5a6b7"),
        "reports@example.test",
        "sent-items",
        "item-1",
        "<message-1@example.test>",
        "conversation-1",
        "chain-1",
        "occurrence-1",
        new string('a', 64),
        new string('b', 64),
        Now.AddDays(-1),
        Now.AddDays(-1),
        ActionActor.SystemWorker("poller"),
        Now.AddDays(-1),
        ActionActor.SystemWorker("poller"));

    private sealed class RecordingStore : ICreateAuditStore
    {
        public List<CreateAuditRequest> Requests { get; } = [];

        public bool Replay { get; init; }
        public AuditPrimaryReportIntent Intent { get; init; }
        public string? IssuedToken { get; init; }
        public long? CommittedVersion { get; init; }

        public Task<CreateAuditOutcome> CreateAsync(CreateAuditRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new CreateAuditOutcome(
                new CreateAuditResult(
                    new CaseIdentity(CaseId, "QDOS", 2026, 214, "QDOS26214") with { AuditReference = "a.QDOS26214" },
                    Guid.NewGuid(),
                    "a.QDOS26214",
                    Replay) { Intent = Intent, IssuedSessionToken = IssuedToken, CommittedVersion = CommittedVersion ?? request.ExpectedVersion + 1 },
                CustodyWorkId));
        }
    }

    private sealed class RecordingPublisher : ICommittedExternalWorkPublisher
    {
        public List<Guid> Published { get; } = [];

        public Task PublishAsync(Guid workItemId, CancellationToken cancellationToken)
        {
            Published.Add(workItemId);
            return Task.CompletedTask;
        }
    }
}
