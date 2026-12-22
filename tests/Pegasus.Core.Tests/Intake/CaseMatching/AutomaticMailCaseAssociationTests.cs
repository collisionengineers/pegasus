using Pegasus.Core.AiWork;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Notifications;

namespace Pegasus.Core.Tests.Intake.CaseMatching;

public sealed class AutomaticMailCaseAssociationTests
{
    private static readonly Guid ReceiptId = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid CaseA = Guid.Parse("20000000-0000-0000-0000-000000000001");
    private static readonly Guid CaseB = Guid.Parse("20000000-0000-0000-0000-000000000002");
    private static readonly Guid CaseC = Guid.Parse("20000000-0000-0000-0000-000000000003");
    private static readonly DateOnly IncidentDate = new(2031, 4, 1);
    private static readonly DateOnly OtherIncidentDate = new(2031, 5, 1);
    private const string OwnClaimToken = "77001ZQ";
    private const string OwnRegistration = "XY21ABC";

    /// <summary>
    /// Every signal contributes its whole candidate set and the sets are
    /// intersected (D16). A registration several Cases share is narrowed by the
    /// message's incident date first (D15); when that leaves none, the
    /// registration contributes nothing and the remaining signals decide.
    /// </summary>
    public static TheoryData<
        string,
        string?,
        Guid[],
        DateOnly?,
        DateOnly?[],
        string?,
        Guid[],
        Guid[],
        Guid[],
        Guid?> Decisions => new()
    {
        { "thread-only", null, [], null, [], "thread-1", [CaseA], [], [], CaseA },
        { "reply-only", null, [], null, [], null, [], [CaseA], [], CaseA },
        { "claim-only", null, [], null, [], null, [], [], [CaseA], CaseA },
        { "registration-only", "AB12CDE", [CaseA], null, [null], null, [], [], [], CaseA },
        {
            "thread-and-reply-agree",
            null, [], null, [], "thread-1", [CaseA], [CaseA], [], CaseA
        },
        {
            "thread-and-claim-agree",
            null, [], null, [], "thread-1", [CaseA], [], [CaseA], CaseA
        },
        {
            "all-four-agree",
            "AB12CDE", [CaseA], IncidentDate, [IncidentDate], "thread-1", [CaseA], [CaseA], [CaseA], CaseA
        },
        {
            "thread-disagrees-with-reply",
            null, [], null, [], "thread-1", [CaseA], [CaseB], [], null
        },
        {
            "thread-disagrees-with-registration",
            "AB12CDE", [CaseA], null, [null], "thread-1", [CaseB], [], [], null
        },
        {
            "two-threads-abstain",
            null, [], null, [], "thread-1", [CaseA, CaseB], [], [], null
        },
        {
            "broad-registration-narrowed-by-agreeing-thread",
            "AB12CDE", [CaseA, CaseB], null, [null, null], "thread-1", [CaseA], [], [], CaseA
        },
        {
            "registration-narrowed-to-one",
            "AB12CDE", [CaseA, CaseB], IncidentDate, [IncidentDate, OtherIncidentDate], null, [], [], [], CaseA
        },
        {
            "registration-narrowed-to-none-contributes-nothing",
            "AB12CDE", [CaseA, CaseB], new DateOnly(2031, 6, 1), [IncidentDate, OtherIncidentDate], null, [], [], [], null
        },
        {
            "registration-narrowed-to-none-does-not-veto-the-thread",
            "AB12CDE", [CaseA, CaseB], new DateOnly(2031, 6, 1), [IncidentDate, OtherIncidentDate],
            "thread-1", [CaseA], [], [], CaseA
        },
        {
            "registration-dates-still-tied",
            "AB12CDE", [CaseA, CaseB], IncidentDate, [IncidentDate, IncidentDate], null, [], [], [], null
        },
        {
            "registration-dates-still-tied-narrowed-by-thread",
            "AB12CDE", [CaseA, CaseB], IncidentDate, [IncidentDate, IncidentDate],
            "thread-1", [CaseA], [], [], CaseA
        },
        {
            "registration-narrowed-to-one-disagrees-with-thread",
            "AB12CDE", [CaseA, CaseB], IncidentDate, [IncidentDate, OtherIncidentDate],
            "thread-1", [CaseB], [], [], null
        },
        { "no-signal-abstains", null, [], null, [], null, [], [], [], null }
    };

    [Theory]
    [MemberData(nameof(Decisions))]
    public async Task AssociatesTheOneCaseEveryNonEmptySignalAgreesOn(
        string row,
        string? registration,
        Guid[] registrationCases,
        DateOnly? incidentDate,
        DateOnly?[] registrationIncidentDates,
        string? thread,
        Guid[] threadCases,
        Guid[] replyCases,
        Guid[] claimCases,
        Guid? expectedCaseId)
    {
        var evidence = Evidence(
            registration,
            registrationCases,
            incidentDate,
            registrationIncidentDates,
            thread,
            threadCases,
            replyCases,
            claimCases);
        var store = new RecordingStore();
        var sut = new AssociateRetainedMailWithCase(
            new EvidenceQueries(evidence),
            store,
            new FixedTimeProvider());

        var outcome = await sut.ExecuteAsync(ReceiptId, IntakeDecision.NeedsSorting);

        Assert.Equal(expectedCaseId is null ? null : AutomaticCaseAssociationOutcome.Associated, outcome);
        if (expectedCaseId is null)
        {
            Assert.True(store.Request is null, $"{row}: an association was requested.");
            return;
        }

        Assert.True(store.Request is not null, $"{row}: no association was requested.");
        Assert.Equal(expectedCaseId, store.Request!.CaseId);
        Assert.Equal(AssociateRetainedMailWithCase.PolicyKey, store.Request.MatchPolicyKey);
        Assert.Equal(4, store.Request.MatchPolicyVersion);
        Assert.Equal($"mail-case-association:{ReceiptId:N}", store.Request.OperationKey);
        Assert.Equal(evidence.Fingerprint, store.Request.ExpectedEvidenceFingerprint);
    }

    /// <summary>
    /// The reason is part of the write's request hash, so it names the signals
    /// that agreed, in one fixed order, and nothing else varies it.
    /// </summary>
    [Fact]
    public async Task NamesEveryAgreeingSignalInTheRecordedReason()
    {
        var store = new RecordingStore();
        var sut = new AssociateRetainedMailWithCase(
            new EvidenceQueries(Evidence(
                "AB12CDE",
                [CaseA],
                IncidentDate,
                [IncidentDate],
                "thread-1",
                [CaseA],
                [CaseA],
                [CaseA])),
            store,
            new FixedTimeProvider());

        await sut.ExecuteAsync(ReceiptId, IntakeDecision.NeedsSorting);

        Assert.Equal(
            "Automatic association from conversation thread, reply headers, claim reference and vehicle registration.",
            store.Request!.Reason);
    }

    [Fact]
    public async Task NamesASingleSignalWithoutAList()
    {
        var store = new RecordingStore();
        var sut = new AssociateRetainedMailWithCase(
            new EvidenceQueries(Evidence(
                null, [], null, [], null, [], [CaseA], [])),
            store,
            new FixedTimeProvider());

        await sut.ExecuteAsync(ReceiptId, IntakeDecision.NeedsSorting);

        Assert.Equal("Automatic association from reply headers.", store.Request!.Reason);
    }

    /// <summary>
    /// The plate the photographs inside the message's PDF read is its
    /// registration when it names none: the
    /// evidence is read with it, and the write re-reads the evidence with it.
    /// </summary>
    [Fact]
    public async Task APhotographReadIsTheRegistrationSignal()
    {
        var queries = new EvidenceQueries(Evidence(
            "SH65HTL", [CaseA], null, [null], null, [], [], []));
        var store = new RecordingStore();
        var sut = new AssociateRetainedMailWithCase(queries, store, new FixedTimeProvider());

        var outcome = await sut.ExecuteAsync(ReceiptId, IntakeDecision.NeedsSorting, photographRegistration: "SH65HTL");

        Assert.Equal(AutomaticCaseAssociationOutcome.Associated, outcome);
        Assert.Equal("SH65HTL", queries.PhotographRegistration);
        Assert.Equal(CaseA, store.Request!.CaseId);
        Assert.Equal("SH65HTL", store.Request.PhotographRegistration);
        Assert.Equal("Automatic association from vehicle registration.", store.Request.Reason);
    }

    // #1470: a Case the recorded principal_case_match eliminated, or an
    // Ambiguous decision, never becomes the mail association target. The
    // intersection runs first, so an eliminated Case still counts.
    public static TheoryData<string, Guid[], Guid[], CaseMatchEvaluationResult?, Guid?> RecordedMatches => new()
    {
        { "eliminated-reg", [CaseA], [], Recorded(CaseMatchOutcome.NoMatch, Eliminated(CaseA)), null },
        { "eliminated-thread", [], [CaseA], Recorded(CaseMatchOutcome.NoMatch, Eliminated(CaseA)), null },
        {
            "redirected-from",
            [CaseA],
            [],
            Recorded(CaseMatchOutcome.NoMatch, Eliminated(CaseC) with { RedirectedFromCaseId = CaseA }),
            null
        },
        { "eliminated-plus-other", [CaseA, CaseB], [], Recorded(CaseMatchOutcome.NoMatch, Eliminated(CaseA)), null },
        { "ambiguous", [CaseA], [], Recorded(CaseMatchOutcome.Ambiguous, Survived(CaseA), Survived(CaseB)), null },
        { "survivor", [CaseA], [], Recorded(CaseMatchOutcome.UniqueMatch, Survived(CaseA)), CaseA },
        { "unrelated-elimination", [CaseA], [], Recorded(CaseMatchOutcome.NoMatch, Eliminated(CaseC)), CaseA },
        { "no-decision", [CaseA], [], null, CaseA }
    };

    [Theory]
    [MemberData(nameof(RecordedMatches))]
    public async Task NeverLinksACaseTheRecordedMatchRuledOut(
        string row,
        Guid[] registrationCases,
        Guid[] threadCases,
        CaseMatchEvaluationResult? decision,
        Guid? expectedCaseId)
    {
        var queries = new EvidenceQueries(Evidence(
            registrationCases.Length == 0 ? null : "AB12CDE",
            registrationCases,
            null,
            registrationCases.Select(_ => (DateOnly?)null).ToArray(),
            threadCases.Length == 0 ? null : "thread-1",
            threadCases,
            [],
            []));
        var store = new RecordingStore();
        var sut = new AssociateRetainedMailWithCase(queries, store, new FixedTimeProvider());

        var outcome = await sut.ExecuteAsync(ReceiptId, IntakeDecision.NeedsSorting, decision);

        Assert.Equal(expectedCaseId is null ? null : AutomaticCaseAssociationOutcome.Associated, outcome);
        Assert.Equal(expectedCaseId, store.Request?.CaseId);
        var expectedReads = decision?.Outcome == CaseMatchOutcome.Ambiguous ? 0 : 1;
        Assert.True(expectedReads == queries.Calls, $"{row}: {queries.Calls} evidence reads, expected {expectedReads}.");
    }

    // #2666: an e-mail that is itself a new instruction with its own claim
    // reference and registration creates its own Case, even when it replies to
    // an e-mail on another Case. Thread and reply headers alone never link a
    // definitive instruction the recorded case match found on no Case, when no
    // claim reference or registration signal (after date narrowing) has one.
    public static TheoryData<string, string?, Guid[], Guid[], Guid[], DateOnly?, DateOnly?[]> NewInstructionShapes => new()
    {
        { "thread-only", "thread-1", [CaseA], [], [], null, [] },
        { "reply-only", null, [], [CaseA], [], null, [] },
        { "thread-and-reply", "thread-1", [CaseA], [CaseA], [], null, [] },
        {
            "registration-narrowed-to-none",
            null, [], [CaseA], [CaseB, CaseC], new DateOnly(2031, 6, 1), [IncidentDate, OtherIncidentDate]
        }
    };

    [Theory]
    [MemberData(nameof(NewInstructionShapes))]
    public async Task DefinitiveNoMatchNeverLinksOnThreadOrReplyAlone(
        string row,
        string? thread,
        Guid[] threadCases,
        Guid[] replyCases,
        Guid[] registrationCases,
        DateOnly? incidentDate,
        DateOnly?[] registrationIncidentDates)
    {
        var queries = new EvidenceQueries(Evidence(
            registrationCases.Length == 0 ? null : OwnRegistration,
            registrationCases,
            incidentDate,
            registrationIncidentDates,
            thread,
            threadCases,
            replyCases,
            []));
        var store = new RecordingStore();
        var sut = new AssociateRetainedMailWithCase(queries, store, new FixedTimeProvider());

        var outcome = await sut.ExecuteAsync(
            ReceiptId,
            IntakeDecision.CaseCreated,
            RecordedMatch("own-keys"));

        Assert.Null(outcome);
        Assert.True(store.Request is null, $"{row}: an association was requested.");
        Assert.Equal(1, queries.Calls);
    }

    /// <summary>
    /// Outside the new-instruction rule every signal still decides as before:
    /// a follow-up that is not an instruction, a definitive instruction
    /// without both keys or a no-match decision, and one a claim reference or
    /// registration signal places. A disagreeing signal is never dropped to
    /// select another.
    /// </summary>
    public static TheoryData<string, IntakeDecision, string, Guid[], Guid[], Guid?> OutsideTheNewInstructionRule => new()
    {
        { "needs-sorting", IntakeDecision.NeedsSorting, "own-keys", [], [], CaseA },
        { "no-recorded-match", IntakeDecision.CaseCreated, "none", [], [], CaseA },
        { "no-keys", IntakeDecision.CaseCreated, "no-keys", [], [], CaseA },
        { "no-claim-key", IntakeDecision.CaseCreated, "no-claim-key", [], [], CaseA },
        { "no-registration-key", IntakeDecision.CaseCreated, "no-registration-key", [], [], CaseA },
        { "claim-signal-agrees", IntakeDecision.CaseCreated, "own-keys", [CaseA], [], CaseA },
        { "registration-signal-agrees", IntakeDecision.CaseCreated, "own-keys", [], [CaseA], CaseA },
        { "claim-signal-disagrees", IntakeDecision.CaseCreated, "own-keys", [CaseB], [], null },
        { "registration-signal-disagrees", IntakeDecision.CaseCreated, "own-keys", [], [CaseB], null }
    };

    [Theory]
    [MemberData(nameof(OutsideTheNewInstructionRule))]
    public async Task ReplyHeadersStillDecideOutsideTheNewInstructionRule(
        string row,
        IntakeDecision intakeDecision,
        string recordedMatch,
        Guid[] claimCases,
        Guid[] registrationCases,
        Guid? expectedCaseId)
    {
        var store = new RecordingStore();
        var sut = new AssociateRetainedMailWithCase(
            new EvidenceQueries(Evidence(
                registrationCases.Length == 0 ? null : OwnRegistration,
                registrationCases,
                null,
                registrationCases.Select(_ => (DateOnly?)null).ToArray(),
                null,
                [],
                [CaseA],
                claimCases)),
            store,
            new FixedTimeProvider());

        var outcome = await sut.ExecuteAsync(ReceiptId, intakeDecision, RecordedMatch(recordedMatch));

        Assert.Equal(expectedCaseId is null ? null : AutomaticCaseAssociationOutcome.Associated, outcome);
        Assert.True(expectedCaseId == store.Request?.CaseId, $"{row}: linked {store.Request?.CaseId}.");
    }

    /// <summary>
    /// Both callers come through the receipt: its own decision reaches the
    /// rule, so a new instruction is refused there and a follow-up with the
    /// same reply headers still links.
    /// </summary>
    [Theory]
    [InlineData(IntakeDecision.CaseCreated, false)]
    [InlineData(IntakeDecision.NeedsSorting, true)]
    public async Task TheReceiptsOwnDecisionReachesTheRule(IntakeDecision intakeDecision, bool links)
    {
        var store = new RecordingStore();
        var sut = new AssociateRetainedMailWithCase(
            new EvidenceQueries(Evidence(null, [], null, [], null, [], [CaseA], [])),
            store,
            new FixedTimeProvider());

        var outcome = await sut.ExecuteForReceiptAsync(
            MailReceipt(intakeDecision, RecordedMatch("own-keys")),
            null,
            CancellationToken.None);

        AutomaticCaseAssociationOutcome? expectedOutcome = links ? AutomaticCaseAssociationOutcome.Associated : null;
        Guid? expectedCaseId = links ? CaseA : null;
        Assert.Equal(expectedOutcome, outcome);
        Assert.Equal(expectedCaseId, store.Request?.CaseId);
    }

    /// <summary>
    /// A receipt with any association row, one staff unlinked included, is
    /// never decided again: no evidence is read and no write is asked for, so
    /// a link an earlier policy version wrote never meets this version's
    /// request under the same operation key.
    /// </summary>
    [Fact]
    public async Task AReceiptStaffUnlinkedIsNeverDecidedAgain()
    {
        var queries = new EvidenceQueries(Evidence(null, [], null, [], null, [], [CaseA], []));
        var store = new RecordingStore();
        var sut = new AssociateRetainedMailWithCase(queries, store, new FixedTimeProvider());

        var outcome = await sut.ExecuteForReceiptAsync(
            MailReceipt(IntakeDecision.NeedsSorting, null) with { ManualAssociationVersion = 1 },
            null,
            CancellationToken.None);

        Assert.Null(outcome);
        Assert.Equal(0, queries.Calls);
        Assert.Null(store.Request);
    }

    /// <summary>
    /// A second copy of an e-mail takes the one Case the other copy holds,
    /// ahead of every signal, of the new-instruction rule and of an Ambiguous
    /// match. No evidence is read and nobody is told of an arrival: the Case's
    /// engineer has already been told about this e-mail.
    /// </summary>
    [Fact]
    public async Task ACopyLinksToTheOtherCopysCaseAheadOfEverySignalAndNotifiesNobody()
    {
        var queries = new EvidenceQueries(Evidence(null, [], null, [], null, [], [CaseB], []))
        {
            Copies = new([CaseA], [CaseA], false)
        };
        var store = new RecordingStore();
        var notifier = new RecordingNotifier();
        var sut = new AssociateRetainedMailWithCase(queries, store, new FixedTimeProvider(), notifier);

        var outcome = await sut.ExecuteForReceiptAsync(
            MailReceipt(IntakeDecision.CaseCreated, Recorded(CaseMatchOutcome.Ambiguous, Survived(CaseB))),
            null,
            CancellationToken.None);

        Assert.Equal(AutomaticCaseAssociationOutcome.Associated, outcome);
        var request = Assert.IsType<AutomaticCaseAssociationRequest>(store.Request);
        Assert.Equal(CaseA, request.CaseId);
        Assert.Equal("same_message", request.MatchPolicyKey);
        Assert.Equal(1, request.MatchPolicyVersion);
        Assert.Equal($"same-message-association:{ReceiptId:N}", request.OperationKey);
        Assert.Equal("Automatic association from the same e-mail.", request.Reason);
        Assert.Null(request.ExpectedEvidenceFingerprint);
        Assert.Equal(0, queries.Calls);
        Assert.Equal(0, notifier.Arrivals);
    }

    /// <summary>
    /// Copies holding two Cases, or one that can take no link, link nothing by
    /// this rule: the four signals decide as they would have.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CopiesWithoutOneLinkableCaseLeaveTheSignalsToDecide(bool twoHeldCases)
    {
        var queries = new EvidenceQueries(Evidence(null, [], null, [], null, [], [], []))
        {
            Copies = twoHeldCases ? new([CaseA, CaseB], [CaseA, CaseB], false) : new([CaseA], [], false)
        };
        var store = new RecordingStore();
        var sut = new AssociateRetainedMailWithCase(queries, store, new FixedTimeProvider());

        var outcome = await sut.ExecuteForReceiptAsync(
            MailReceipt(IntakeDecision.NeedsSorting, null), null, CancellationToken.None);

        Assert.Null(outcome);
        Assert.Equal(1, queries.Calls);
        Assert.Null(store.Request);
    }

    /// <summary>
    /// Through the processor, on the attempt that resumes a recorded evaluation
    /// and on a redelivery of completed work: a copy's Case shuts out the
    /// recorded unique match and the four signals, and its engineer is not told
    /// of the e-mail again. The row with no copies shows the same arrangement
    /// does link and notify by the recorded match.
    /// </summary>
    [Theory]
    [InlineData("no copy", false)]
    [InlineData("no copy", true)]
    [InlineData("match elsewhere", false)]
    [InlineData("match elsewhere", true)]
    [InlineData("match the same", false)]
    [InlineData("match the same", true)]
    [InlineData("archived", false)]
    [InlineData("archived", true)]
    [InlineData("two held", false)]
    [InlineData("two held", true)]
    public async Task AProcessedCopyIsPlacedByTheOtherCopysCaseOrNotAtAll(string shape, bool redelivered)
    {
        var (held, linkable, matched) = shape switch
        {
            "no copy" => (Array.Empty<Guid>(), Array.Empty<Guid>(), CaseB),
            "match elsewhere" => (new[] { CaseA }, new[] { CaseA }, CaseB),
            "match the same" => (new[] { CaseA }, new[] { CaseA }, CaseA),
            "archived" => (new[] { CaseA }, Array.Empty<Guid>(), CaseB),
            _ => (new[] { CaseA, CaseC }, new[] { CaseA, CaseC }, CaseB)
        };
        var store = new RecordingStore();
        var notifier = new RecordingNotifier();
        // A thread on a third Case competes wherever the signals are still read.
        var queries = new EvidenceQueries(Evidence(null, [], null, [], "thread-1", [CaseB], [], []))
        {
            Copies = new(held, linkable, TriageOpened: false)
        };
        var allocations = 0;

        await ProcessMailAsync(
            MailReceipt(IntakeDecision.CaseCreated, Recorded(CaseMatchOutcome.UniqueMatch, Survived(matched))),
            redelivered,
            store,
            queries,
            notifier,
            () => allocations++);

        Guid[] linked = shape switch
        {
            "no copy" => [CaseB],
            "match elsewhere" or "match the same" => [CaseA],
            _ => []
        };
        Assert.Equal(linked, store.Requests.Select(request => request.CaseId));
        Assert.Equal(shape == "no copy" ? 1 : 0, notifier.Arrivals);
        Assert.Equal(shape == "no copy" ? 1 : 0, allocations);
    }

    /// <summary>
    /// The other copy commits its Case after the association step looked and
    /// before the read that stops allocation: the step is taken again, so the
    /// copy is not left with nothing opened and nothing linked.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACopyCommittedBetweenTheReadsIsStillLinked(bool redelivered)
    {
        var store = new RecordingStore();
        var notifier = new RecordingNotifier();
        var queries = new EvidenceQueries(Evidence(null, [], null, [], null, [], [], []))
        {
            Copies = new([CaseA], [CaseA], TriageOpened: false),
            CopiesSeenFirst = SameMailCopies.None
        };
        var allocations = 0;

        await ProcessMailAsync(
            MailReceipt(IntakeDecision.CaseCreated, null),
            redelivered,
            store,
            queries,
            notifier,
            () => allocations++);

        Assert.Equal(CaseA, Assert.Single(store.Requests).CaseId);
        Assert.Equal(0, notifier.Arrivals);
        Assert.Equal(0, allocations);
    }

    private static async Task ProcessMailAsync(
        IntakeReceipt receipt,
        bool redelivered,
        RecordingStore store,
        EvidenceQueries queries,
        RecordingNotifier notifier,
        Action allocationAttempted)
    {
        var now = new FixedTimeProvider().GetUtcNow();
        var stagedReceiptId = Guid.NewGuid();
        var evaluation = new IntakeEvaluationRevision(Guid.NewGuid(), stagedReceiptId, receipt.Id, 1, now);
        var workItem = new IntakeWorkItem(
            Guid.NewGuid(),
            stagedReceiptId,
            "mailbox:copy:0",
            IntakeWorkState.Processing,
            1,
            now,
            "lease-token",
            now.AddMinutes(5),
            receipt.Id,
            FailureCode: null,
            HasPendingEvaluation: true);
        var staged = new IntakeStagedReceipt(
            stagedReceiptId,
            receipt.SourceFileName,
            receipt.MediaType,
            receipt.SourceLength,
            receipt.SourceHash,
            receipt.SourceIdentity,
            receipt.ReceivedAtUtc,
            "system-worker:mailbox",
            "staging/copy",
            receipt.ReceivedAtUtc);
        var current = receipt;
        store.OnAssociate = request =>
            current = current with { ManualAssociationVersion = 1, ManualLinkedCaseId = request.CaseId };

        var work = ProcessQueuedIntakeTransientFailureTests.ProxyStub.For<IIntakeWorkStore>((method, _) => method switch
        {
            nameof(IIntakeWorkStore.ClaimProcessingAsync) =>
                Task.FromResult<(IntakeWorkItem WorkItem, IntakeStagedReceipt Receipt)?>(
                    redelivered ? null : (workItem, staged)),
            nameof(IIntakeWorkStore.GetCompletedEvaluationAsync) =>
                Task.FromResult<IntakeEvaluationRevision?>(evaluation),
            nameof(IIntakeWorkStore.RecordEvaluationAsync) => Task.FromResult(evaluation),
            nameof(IIntakeWorkStore.CompleteProcessingAsync) => Task.CompletedTask,
            _ => throw new NotSupportedException($"Unexpected call to IIntakeWorkStore.{method}")
        });
        var receipts = ProcessQueuedIntakeTransientFailureTests.ProxyStub.For<IIntakeReceiptQueries>(
            (method, _) => method == nameof(IIntakeReceiptQueries.GetAsync)
                ? Task.FromResult<IntakeReceipt?>(current)
                : throw new NotSupportedException($"Unexpected call to IIntakeReceiptQueries.{method}"));
        var allocate = ProcessQueuedIntakeTransientFailureTests.ProxyStub.For<IAllocateIntake>((_, _) =>
        {
            allocationAttempted();
            return Task.FromResult<IntakeAllocationResult?>(null);
        });
        var artifacts = ProcessQueuedIntakeTransientFailureTests.ProxyStub.For<IIntakeArtifactStore>(
            (_, _) => Task.FromResult(true));
        var processor = new ProcessQueuedIntake(
            work,
            artifacts,
            new ProcessIntake(null!, null!, artifacts, null!, null!, null!, [], null!, new FixedTimeProvider()),
            receipts,
            null!,
            null!,
            store,
            allocate,
            new FixedTimeProvider(),
            null!,
            automaticMailCaseAssociation: new AssociateRetainedMailWithCase(
                queries, store, new FixedTimeProvider(), notifier),
            caseNotifier: notifier);

        await processor.ProcessAsync(stagedReceiptId);
    }

    private static AutomaticMailCaseAssociationEvidence Evidence(
        string? registration,
        Guid[] registrationCases,
        DateOnly? incidentDate,
        DateOnly?[] registrationIncidentDates,
        string? thread,
        Guid[] threadCases,
        Guid[] replyCases,
        Guid[] claimCases) =>
        new(
            ReceiptId,
            3,
            "mailbox-1",
            thread,
            registration,
            incidentDate,
            threadCases,
            replyCases,
            claimCases,
            registrationCases
                .Select((caseId, index) => new MailAssociationRegistrationCandidate(
                    caseId,
                    index < registrationIncidentDates.Length ? registrationIncidentDates[index] : null))
                .ToArray());

    private static CaseMatchEvaluationResult? RecordedMatch(string shape) => shape switch
    {
        "none" => null,
        "no-keys" => NoMatchOn(CaseMatchOutcome.NoKeys, null, null),
        "no-claim-key" => NoMatchOn(CaseMatchOutcome.NoMatch, null, OwnRegistration),
        "no-registration-key" => NoMatchOn(CaseMatchOutcome.NoMatch, OwnClaimToken, null),
        _ => NoMatchOn(CaseMatchOutcome.NoMatch, OwnClaimToken, OwnRegistration)
    };

    /// <summary>A decision with no candidates, as the case match records one.</summary>
    private static CaseMatchEvaluationResult NoMatchOn(
        CaseMatchOutcome outcome,
        string? claimToken,
        string? registration) => new(
            outcome,
            null,
            null,
            new(claimToken, registration, claimToken is null ? null : "EXAMPLE", null, IncidentDate),
            [],
            "No case of the Principal matches any extracted key.",
            PrincipalCaseMatchPolicy.Key,
            PrincipalCaseMatchPolicy.Version);

    private static IntakeReceipt MailReceipt(
        IntakeDecision intakeDecision,
        CaseMatchEvaluationResult? caseMatchDecision) => new(
            ReceiptId,
            "instruction.eml",
            "message/rfc822",
            1,
            new string('a', 64),
            new(IntakeSourceChannel.Mailbox, "mail-receipt-token"),
            DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch,
            intakeDecision,
            "Recorded for the test.",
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
            CaseMatchDecision: caseMatchDecision);

    private static CaseMatchCandidateEvaluation Eliminated(Guid caseId) => new(
        caseId,
        ["vehicle-registration"],
        ["The message claim reference '49569/1' contradicts the case's '39569/1'."]);

    private static CaseMatchCandidateEvaluation Survived(Guid caseId) => new(
        caseId,
        ["vehicle-registration"],
        []);

    private static CaseMatchEvaluationResult Recorded(
        CaseMatchOutcome outcome,
        params CaseMatchCandidateEvaluation[] candidates) => new(
            outcome,
            outcome == CaseMatchOutcome.UniqueMatch ? candidates[0].CaseId : null,
            null,
            new(null, "AB12CDE", null, null, null),
            candidates,
            "Recorded for the test.",
            PrincipalCaseMatchPolicy.Key,
            PrincipalCaseMatchPolicy.Version);

    private sealed class EvidenceQueries(AutomaticMailCaseAssociationEvidence evidence)
        : IAutomaticMailCaseAssociationEvidenceQueries
    {
        public int Calls { get; private set; }

        public string? PhotographRegistration { get; private set; }

        public SameMailCopies Copies { get; init; } = SameMailCopies.None;

        /// <summary>What the first read sees, before the other copy has committed.</summary>
        public SameMailCopies? CopiesSeenFirst { get; set; }

        public Task<SameMailCopies> GetCopiesAsync(Guid intakeReceiptId, CancellationToken cancellationToken)
        {
            var seen = CopiesSeenFirst ?? Copies;
            CopiesSeenFirst = null;
            return Task.FromResult(seen);
        }

        public Task<AutomaticMailCaseAssociationEvidence?> GetAsync(
            Guid intakeReceiptId,
            string? photographRegistration,
            CancellationToken cancellationToken)
        {
            Calls++;
            PhotographRegistration = photographRegistration;
            return Task.FromResult<AutomaticMailCaseAssociationEvidence?>(evidence);
        }
    }

    private sealed class RecordingStore : IAutomaticCaseAssociationStore
    {
        public AutomaticCaseAssociationRequest? Request { get; private set; }

        public List<AutomaticCaseAssociationRequest> Requests { get; } = [];

        public Action<AutomaticCaseAssociationRequest>? OnAssociate { get; set; }

        public Task<AutomaticCaseAssociationOutcome> AssociateFromMatchAsync(
            AutomaticCaseAssociationRequest request,
            DateTimeOffset occurredAtUtc,
            CancellationToken cancellationToken)
        {
            Request = request;
            Requests.Add(request);
            OnAssociate?.Invoke(request);
            return Task.FromResult(AutomaticCaseAssociationOutcome.Associated);
        }
    }

    private sealed class RecordingNotifier : ICaseStaffNotifier
    {
        public int Arrivals { get; private set; }

        public Task<StaffNotification?> NotifyMailArrivalAsync(
            Guid caseId,
            Guid intakeReceiptId,
            ActionActor? actor,
            CancellationToken cancellationToken)
        {
            Arrivals++;
            return Task.FromResult<StaffNotification?>(null);
        }

        public Task<StaffNotification?> NotifyAsync(
            StaffNotificationCause cause,
            Guid caseId,
            ActionActor? actor,
            string? section,
            string? registration,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<StaffNotification?> NotifyAsync(
            StaffNotificationCause cause,
            Guid caseId,
            string reference,
            Guid? assignedEngineerId,
            ActionActor? actor,
            string? section,
            string? registration,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<StaffNotification?> NotifyCancellationReceivedAsync(
            Guid caseId,
            ActionActor? actor,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<StaffNotification?> NotifyAiDraftReadyAsync(AiJobRecord job, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 8, 20, 9, 0, 0, TimeSpan.Zero);
    }
}
