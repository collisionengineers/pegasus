using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Tests.Assessment;
using Pegasus.Core.Tests.Workflow;
using Pegasus.Core.Triage;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Tests.Intake;

/// <summary>
/// The staff decision to add an upload to an existing Case: the refusals that
/// come before any claim, the repeat of an identical decision, the one claim
/// and link under it, a typed reference resolving to one Case or none, the
/// Cases every receipt of a set may join, and the group's single decision.
/// </summary>
public sealed class UploadAttachmentDecisionTests
{
    private static readonly ActionActor Staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);

    private static readonly Guid Case = Guid.NewGuid();

    private static readonly Guid OtherCase = Guid.NewGuid();

    [Fact]
    public void TheOperationKeyNamesTheDecisionAlone()
    {
        var operation = Guid.NewGuid();
        var receipt = Guid.NewGuid();
        var first = UploadAttachmentDecision.OperationKey("upload-attach", operation, receipt, Case, 3, 7, Staff);
        var again = UploadAttachmentDecision.OperationKey("upload-attach", operation, receipt, Case, 3, 7, Staff);

        Assert.Equal(first, again);
        Assert.StartsWith("upload-confirm:", first, StringComparison.Ordinal);
        Assert.Equal("upload-confirm:".Length + 32, first.Length);
        Assert.Matches("^[0-9a-f]{32}$", first["upload-confirm:".Length..]);
        Assert.NotEqual(first, UploadAttachmentDecision.OperationKey("upload-attach", operation, receipt, OtherCase, 3, 7, Staff));
        Assert.NotEqual(first, UploadAttachmentDecision.OperationKey("upload-attach", operation, receipt, Case, 4, 7, Staff));
        Assert.NotEqual(
            first,
            UploadAttachmentDecision.OperationKey("upload-attach", operation, receipt, Case, 3, 7, ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer])));
        Assert.NotEqual(first, UploadAttachmentDecision.OperationKey("upload-attach-group:x", operation, receipt, Case, 3, 7, Staff));
    }

    [Fact]
    public async Task AttachRefusesBeforeAnyClaimWhenTheUploadChangedOrTheCaseIsTaken()
    {
        var changed = Receipt(version: 7);
        var elsewhere = Receipt(manualCase: OtherCase, manualReference: "OTHER/2031/1");
        var unoffered = Receipt();
        var harness = NewHarness()
            .With(changed)
            .With(elsewhere)
            .With(unoffered)
            .Offering(changed.Id, Case, version: 1)
            .Offering(elsewhere.Id, Case, version: 1);

        var decision = harness.Decision();
        var input = new UploadAttachmentInput(Guid.NewGuid(), ExpectedReceiptVersion: 0, ExpectedCaseVersion: 1);

        Assert.Equal(
            UploadAttachmentRefusal.ReceiptNotFound,
            (await decision.AttachAsync(Guid.NewGuid(), Case, input, Staff)).Refusal);
        Assert.Equal(
            UploadAttachmentRefusal.Incomplete,
            (await decision.AttachAsync(changed.Id, Case, input with { OperationId = Guid.Empty }, Staff)).Refusal);
        Assert.Equal(
            UploadAttachmentRefusal.TargetNotChosen,
            (await decision.AttachAsync(changed.Id, null, input, Staff)).Refusal);
        Assert.Equal(
            UploadAttachmentRefusal.NoSingleTarget,
            (await decision.AttachAsync(changed.Id, Guid.Empty, input, Staff)).Refusal);
        Assert.Equal(
            UploadAttachmentRefusal.ReceiptChanged,
            (await decision.AttachAsync(changed.Id, Case, input, Staff)).Refusal);
        var taken = await decision.AttachAsync(elsewhere.Id, Case, input with { ExpectedReceiptVersion = 0 }, Staff);
        Assert.Equal(UploadAttachmentRefusal.AssociatedElsewhere, taken.Refusal);
        Assert.Equal("OTHER/2031/1", taken.CurrentCaseReference);
        Assert.Equal(
            UploadAttachmentRefusal.DestinationUnavailable,
            (await decision.AttachAsync(unoffered.Id, Case, input, Staff)).Refusal);
        Assert.Equal(
            UploadAttachmentRefusal.CaseChanged,
            (await decision.AttachAsync(
                changed.Id, Case, input with { ExpectedReceiptVersion = 7, ExpectedCaseVersion = 2 }, Staff)).Refusal);

        Assert.Empty(harness.Leases.Claims);
        Assert.Empty(harness.Links.Requests);
    }

    [Fact]
    public async Task AttachAcknowledgesTheIdenticalDecisionAndRefusesAnotherOnTheSameCase()
    {
        var operation = Guid.NewGuid();
        var mine = Receipt() with
        {
            ManualAssociationVersion = 1,
            ManualLinkedCaseId = Case,
            ManualLinkedCaseReference = "MINE/2031/2"
        };
        mine = mine with
        {
            ManualAssociationOperationKey = UploadAttachmentDecision.OperationKey("upload-attach", operation, mine.Id, Case, 0, 1, Staff)
        };
        var theirs = Receipt(manualCase: Case, manualReference: "THEIRS/2031/3", manualKey: "upload-confirm:someotherdecisionaltogther1");
        var harness = NewHarness().With(mine).With(theirs);
        var decision = harness.Decision();
        var input = new UploadAttachmentInput(operation, ExpectedReceiptVersion: 0, ExpectedCaseVersion: 1);

        var replayed = await decision.AttachAsync(mine.Id, Case, input, Staff);
        Assert.True(replayed.Linked);
        Assert.True(replayed.Replayed);
        Assert.Equal("MINE/2031/2", replayed.CurrentCaseReference);

        var refused = await decision.AttachAsync(theirs.Id, Case, input with { OperationId = Guid.NewGuid() }, Staff);
        Assert.False(refused.Linked);
        Assert.Equal(UploadAttachmentRefusal.AssociatedByAnotherDecision, refused.Refusal);

        Assert.Empty(harness.Leases.Claims);
        Assert.Empty(harness.Links.Requests);
    }

    [Fact]
    public async Task AttachClaimsTheCaseAuthorityAndLinksUnderIt()
    {
        var receipt = Receipt();
        var harness = NewHarness().With(receipt).Offering(receipt.Id, Case, version: 1);
        var operation = Guid.NewGuid();

        var outcome = await harness.Decision().AttachAsync(
            receipt.Id, Case, new UploadAttachmentInput(operation, ExpectedReceiptVersion: 0, ExpectedCaseVersion: 1), Staff);

        Assert.True(outcome.Linked);
        Assert.False(outcome.Replayed);
        Assert.Equal(Case, outcome.Destination?.CaseId);
        var claim = Assert.Single(harness.Leases.Claims);
        Assert.Equal(Case, claim.CaseId);
        Assert.Equal(1, claim.ExpectedVersion);
        var key = UploadAttachmentDecision.OperationKey("upload-attach", operation, receipt.Id, Case, 0, 1, Staff);
        Assert.Equal($"upload-attach-lease:{key}", claim.OperationKey);
        var link = Assert.IsType<LinkIntakeRequest>(Assert.Single(harness.Links.Requests));
        Assert.Equal(receipt.Id, link.ReceiptId);
        Assert.Equal(Case, link.CaseId);
        Assert.Equal(0, link.ExpectedIntakeVersion);
        Assert.Equal(ScriptedCaseLeases.Token, link.EditLeaseToken);
        Assert.Equal(key, link.OperationKey);
    }

    [Fact]
    public async Task AttachAnswersCouldNotLinkWhenTheLinkIsRefused()
    {
        var receipt = Receipt();
        var harness = NewHarness().With(receipt).Offering(receipt.Id, Case, version: 1);
        harness.Links.Refusal = new InvalidOperationException("The case moved on.");

        var outcome = await harness.Decision().AttachAsync(
            receipt.Id, Case, new UploadAttachmentInput(Guid.NewGuid(), ExpectedReceiptVersion: 0, ExpectedCaseVersion: 1), Staff);

        Assert.Equal(UploadAttachmentRefusal.CouldNotLink, outcome.Refusal);
        Assert.Single(harness.Links.Requests);
    }

    [Fact]
    public async Task APreparedTargetIsOneCaseTheReferenceResolvesToOrNone()
    {
        var receipt = Receipt();
        var harness = NewHarness()
            .With(receipt)
            .Offering(receipt.Id, Case, version: 4)
            .Offering(receipt.Id, OtherCase, version: 4);
        harness.Search.Items = [Item(Case, "QDOS/2031/001"), Item(OtherCase, "QDOS/2031/002")];
        var decision = harness.Decision();
        var operation = Guid.NewGuid();

        var exact = await decision.PrepareByReferenceAsync(receipt.Id, "qdos/2031/002", operation, ExpectedReceiptVersion: 0, actor: Staff);
        Assert.NotNull(exact);
        Assert.Equal(OtherCase, exact.Destination.CaseId);
        Assert.Equal(new UploadAttachmentInput(operation, 0, 4), exact.Input);

        // Two candidates and no exact one: nothing is prepared, since text is not consent.
        Assert.Null(await decision.PrepareByReferenceAsync(receipt.Id, "QDOS/2031/00", operation, ExpectedReceiptVersion: 0, actor: Staff));
        Assert.Null(await decision.PrepareByReferenceAsync(receipt.Id, " ", operation, ExpectedReceiptVersion: 0, actor: Staff));
        Assert.Null(await decision.PrepareByReferenceAsync(receipt.Id, "QDOS/2031/001", Guid.Empty, ExpectedReceiptVersion: 0, actor: Staff));
        Assert.Null(await decision.PrepareByReferenceAsync(receipt.Id, "QDOS/2031/001", operation, ExpectedReceiptVersion: 9, actor: Staff));

        var chosen = await decision.PrepareByCaseAsync(receipt.Id, Case, operation, ExpectedReceiptVersion: 0, actor: Staff);
        Assert.Equal(Case, chosen?.Destination.CaseId);
        Assert.Null(await decision.PrepareByCaseAsync(receipt.Id, Guid.Empty, operation, ExpectedReceiptVersion: 0, actor: Staff));
        Assert.Empty(harness.Links.Requests);
    }

    [Fact]
    public async Task SearchKeepsOnlyTheCasesEveryReceiptMayJoin()
    {
        var first = Receipt();
        var second = Receipt();
        var harness = NewHarness()
            .With(first)
            .With(second)
            .Suggesting(first.Id, Destination(Case), Destination(OtherCase))
            .Suggesting(second.Id, Destination(Case));

        var suggestions = await harness.Decision().SuggestAsync([first.Id, second.Id], Staff);
        Assert.Equal(Case, Assert.Single(suggestions).CaseId);
        Assert.Empty(await harness.Decision().SuggestAsync([first.Id, Guid.NewGuid()], Staff));
        Assert.Empty(await harness.Decision().SuggestAsync([], Staff));
        Assert.Empty(await harness.Decision().SearchAsync([first.Id, Guid.Empty], "term", Staff));
    }

    [Fact]
    public async Task AGroupIsAddedUnderOneClaimThatIsReleased()
    {
        var first = Receipt();
        var second = Receipt();
        var harness = NewHarness().With(first).With(second).Authority(Case, version: 2);
        var operation = Guid.NewGuid();

        var outcome = await harness.Decision().AttachGroupAsync(
            Guid.NewGuid(), [first.Id, second.Id], Case, operation,
            new Dictionary<Guid, long> { [first.Id] = 0, [second.Id] = 0 }, ExpectedCaseVersion: 2, actor: Staff);

        Assert.True(outcome.Linked);
        var group = Assert.IsType<LinkIntakeGroupRequest>(Assert.Single(harness.Links.Requests));
        Assert.Equal(Case, group.CaseId);
        Assert.Equal(2, group.ExpectedCaseVersion);
        Assert.Equal(ScriptedCaseLeases.Token, group.EditLeaseToken);
        Assert.Equal(
            UploadAttachmentDecision.OperationKey($"upload-attach-group:{group.GroupId:N}", operation, second.Id, Case, 0, 3, Staff),
            group.Members[1].OperationKey);
        var release = Assert.Single(harness.Leases.Releases);
        Assert.Equal(Case, release.CaseId);
    }

    [Fact]
    public async Task AGroupAnswersTheDecisionAlreadyRecorded()
    {
        var operation = Guid.NewGuid();
        var groupId = Guid.NewGuid();
        var receipt = Receipt();
        var key = UploadAttachmentDecision.OperationKey($"upload-attach-group:{groupId:N}", operation, receipt.Id, Case, 0, 2, Staff);
        var harness = NewHarness().With(receipt with
        {
            ManualAssociationVersion = 1,
            ManualLinkedCaseId = Case,
            ManualLinkedCaseReference = "MINE/2031/9",
            ManualAssociationOperationKey = key
        });

        var outcome = await harness.Decision().AttachGroupAsync(
            groupId, [receipt.Id], Case, operation, new Dictionary<Guid, long> { [receipt.Id] = 0 }, ExpectedCaseVersion: 2, actor: Staff);

        Assert.True(outcome.Linked);
        Assert.Equal("MINE/2031/9", outcome.Reference);
        Assert.Empty(harness.Links.Requests);
        Assert.Empty(harness.Leases.Claims);
    }

    private static CaseSearchItem Item(Guid caseId, string reference) => new(
        caseId, reference, null, CaseType.Inspection, "QDOS", CaseLifecycleState.Review, null, null, null, null,
        DateTimeOffset.UnixEpoch, "Email", DateTimeOffset.UnixEpoch);

    private static IntakeAssociationDestination Destination(Guid caseId, long version = 1, bool triage = false)
    {
        var reference = "REF" + caseId.ToString("N")[..10];
        return new IntakeAssociationDestination(caseId, reference, null, null, null, version)
        {
            TriageState = triage ? TriageState.Open : null
        };
    }

    /// <summary>
    /// An uploaded instruction-bearing file whose Case is still staff's to
    /// choose, or, with the manual fields, one a staff decision already placed.
    /// </summary>
    private static IntakeReceipt Receipt(
        long version = 0,
        Guid? manualCase = null,
        string? manualReference = null,
        string? manualKey = null) => new(
        Guid.NewGuid(),
        "upload.pdf",
        "application/pdf",
        10,
        new string('a', 64),
        new IntakeSourceIdentity(IntakeSourceChannel.ManualUpload, Guid.NewGuid().ToString("N")),
        DateTimeOffset.UnixEpoch,
        DateTimeOffset.UnixEpoch,
        IntakeDecision.OcrRequired,
        "Little text was read.",
        [],
        [],
        null,
        [],
        null,
        null,
        false,
        "test-reader",
        "1",
        null,
        null,
        Version: version,
        ManualLinkedCaseId: manualCase,
        ManualAssociationVersion: manualCase is null ? null : 1,
        ManualLinkedCaseReference: manualReference,
        ManualAssociationOperationKey: manualKey);

    private static Harness NewHarness() => new();

    private sealed class Harness
    {
        public Dictionary<Guid, IntakeReceipt> Receipts { get; } = [];

        public Dictionary<(Guid ReceiptId, Guid CaseId), (long Version, bool Triage)> Offered { get; } = [];

        public Dictionary<Guid, IntakeAssociationDestination[]> Suggested { get; } = [];

        public (Guid CaseId, long Version)? AuthorityFor { get; set; }

        public ListSearch Search { get; } = new();

        public RecordingLinks Links { get; } = new();

        public ScriptedCaseLeases Leases { get; } = new();

        public Harness With(IntakeReceipt receipt)
        {
            Receipts[receipt.Id] = receipt;
            return this;
        }

        public Harness Offering(Guid receiptId, Guid caseId, long version, bool triage = false)
        {
            Offered[(receiptId, caseId)] = (version, triage);
            return this;
        }

        public Harness Suggesting(Guid receiptId, params IntakeAssociationDestination[] destinations)
        {
            Suggested[receiptId] = destinations;
            return this;
        }

        public Harness Authority(Guid caseId, long version)
        {
            AuthorityFor = (caseId, version);
            return this;
        }

        public UploadAttachmentDecision Decision() => new(
            new ReceiptReads(Receipts),
            new DestinationReads(Offered, Suggested, AuthorityFor),
            Search,
            Links,
            new OneCommandEditAuthority(new CaseEditLeases(Leases, new RecordingCaseEditSignal()), new UnusedEditScopes()));
    }

    private sealed class ReceiptReads(IReadOnlyDictionary<Guid, IntakeReceipt> receipts) : IGetIntake
    {
        public Task<IntakeReceipt?> ExecuteAsync(GetIntakeQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult(receipts.GetValueOrDefault(query.ReceiptId));
    }

    private sealed class DestinationReads(
        Dictionary<(Guid ReceiptId, Guid CaseId), (long Version, bool Triage)> offered,
        Dictionary<Guid, IntakeAssociationDestination[]> suggested,
        (Guid CaseId, long Version)? authority) : IIntakeAssociationDestinationQueries
    {
        public Task<IReadOnlyList<IntakeAssociationDestination>> GetSuggestedAsync(
            IntakeReceipt receipt, ActionActor actor, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<IntakeAssociationDestination>>(
                suggested.TryGetValue(receipt.Id, out var destinations) ? destinations : []);

        public Task<IReadOnlyList<IntakeAssociationDestination>> SearchAsync(
            IntakeReceipt receipt, string term, ActionActor actor, CancellationToken cancellationToken = default) =>
            GetSuggestedAsync(receipt, actor, cancellationToken);

        public Task<IReadOnlyList<IntakeAssociationDestination>> SearchToChangeAsync(
            IntakeReceipt receipt, string term, ActionActor actor, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IntakeAssociationDestination?> GetAsync(
            IntakeReceipt receipt, Guid caseId, ActionActor actor, CancellationToken cancellationToken = default)
        {
            var destination = offered.TryGetValue((receipt.Id, caseId), out var offer)
                ? Destination(caseId, offer.Version, offer.Triage)
                : null;
            return Task.FromResult(destination);
        }

        public Task<IntakeAssociationDestination?> GetAuthorityAsync(
            Guid caseId, ActionActor actor, CancellationToken cancellationToken = default)
        {
            var destination = authority is { } known && known.CaseId == caseId
                ? Destination(known.CaseId, known.Version)
                : null;
            return Task.FromResult(destination);
        }
    }

    private sealed class ListSearch : ISearchCases
    {
        public List<CaseSearchItem> Items { get; set; } = [];

        public Task<SearchCasesResult> ExecuteAsync(SearchCasesQuery query, CancellationToken cancellationToken) =>
            Task.FromResult(new SearchCasesResult(Items.Take(query.PageSize).ToArray(), query.Page, query.PageSize, false, false));
    }

    private sealed class RecordingLinks : ILinkIntake
    {
        public List<object> Requests { get; } = [];

        public Exception? Refusal { get; set; }

        public Task ExecuteAsync(LinkIntakeRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Refusal is { } refusal ? Task.FromException(refusal) : Task.CompletedTask;
        }

        public Task ExecuteGroupAsync(LinkIntakeGroupRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Refusal is { } refusal ? Task.FromException(refusal) : Task.CompletedTask;
        }
    }
}
