using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Tests.Lifecycle;

/// <summary>
/// Query acts take no lease, expected version or reason. Open returns the
/// query id. Exactly one of a message and a channel.
/// </summary>
public sealed class CaseQueryLifecycleTests
{
    private static readonly Guid CaseId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
    private static readonly ActionActor Actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);

    private static readonly CaseQueryCategory[] ExpectedTpiCategories =
    [
        CaseQueryCategory.Pav,
        CaseQueryCategory.Salvage,
        CaseQueryCategory.RepairCosts,
        CaseQueryCategory.Consistency
    ];

    private static readonly CaseQueryCategory[] ExpectedClientCategories =
    [
        CaseQueryCategory.Pav,
        CaseQueryCategory.Salvage,
        CaseQueryCategory.RepairCosts
    ];

    [Fact]
    public async Task OpenReturnsTheQueryIdTheStoreRecorded()
    {
        var store = new QueryStore();
        var request = new OpenCaseQueryRequest(
            CaseId, Actor, "open-phone", null, CaseQueryChannel.Phone, "Called.",
            CaseQueryCategoryType.TpiQuery, CaseQueryCategory.RepairCosts);
        var id = await new OpenCaseQuery(store).ExecuteAsync(request, default);
        Assert.Equal(store.OpenedId, id);
        Assert.Equal(request, store.Opened);
    }

    [Fact]
    public void ExistingOpenRequestSerializationAndReplayMaterialIncludeCategoryAndOmitNullWhatsApp()
    {
        var request = new OpenCaseQueryRequest(
            CaseId, Actor, "open-phone", null, CaseQueryChannel.Phone, "Called.",
            CaseQueryCategoryType.Miscellaneous, null);
        var expectedShape = new
        {
            request.CaseId,
            request.Actor,
            request.OperationKey,
            request.RetainedMessageId,
            request.Channel,
            request.Details,
            request.CategoryType,
            request.Category
        };
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(expectedShape), System.Text.Json.JsonSerializer.Serialize(request));
    }

    [Fact]
    public async Task MarkDoneReopenAssignAndChangeCategoryReachTheStoreWithoutALease()
    {
        var store = new QueryStore();
        var queryId = Guid.NewGuid();
        var act = new CaseQueryActRequest(queryId, Actor, "act");
        await new MarkCaseQueryDone(store).ExecuteAsync(act, default);
        await new ReopenCaseQuery(store).ExecuteAsync(act, default);
        var assign = new AssignCaseQueryRequest(queryId, Actor, "assign", null);
        await new AssignCaseQuery(store).ExecuteAsync(assign, default);
        var changeCategory = new ChangeCaseQueryCategoryRequest(
            queryId, Actor, "change-cat", CaseQueryCategoryType.ClientQuery, CaseQueryCategory.Pav);
        await new ChangeCaseQueryCategory(store).ExecuteAsync(changeCategory, default);
        Assert.Equal(act, store.Marked);
        Assert.Equal(act, store.Reopened);
        Assert.Equal(assign, store.Assigned);
        Assert.Equal(changeCategory, store.CategoryChanged);
    }

    [Fact]
    public void AllowedCategoriesMatchTheOperatorLists()
    {
        Assert.Equal(ExpectedTpiCategories, CaseQueryRules.AllowedCategories(CaseQueryCategoryType.TpiQuery));
        Assert.Equal(ExpectedClientCategories, CaseQueryRules.AllowedCategories(CaseQueryCategoryType.ClientQuery));
        Assert.Empty(CaseQueryRules.AllowedCategories(CaseQueryCategoryType.Miscellaneous));
    }

    [Theory]
    [InlineData("tpi-pav", CaseQueryCategoryType.TpiQuery, CaseQueryCategory.Pav, true)]
    [InlineData("tpi-salvage", CaseQueryCategoryType.TpiQuery, CaseQueryCategory.Salvage, true)]
    [InlineData("tpi-repair-costs", CaseQueryCategoryType.TpiQuery, CaseQueryCategory.RepairCosts, true)]
    [InlineData("tpi-consistency", CaseQueryCategoryType.TpiQuery, CaseQueryCategory.Consistency, true)]
    [InlineData("tpi-none", CaseQueryCategoryType.TpiQuery, null, false)]
    [InlineData("client-pav", CaseQueryCategoryType.ClientQuery, CaseQueryCategory.Pav, true)]
    [InlineData("client-salvage", CaseQueryCategoryType.ClientQuery, CaseQueryCategory.Salvage, true)]
    [InlineData("client-repair-costs", CaseQueryCategoryType.ClientQuery, CaseQueryCategory.RepairCosts, true)]
    [InlineData("client-consistency", CaseQueryCategoryType.ClientQuery, CaseQueryCategory.Consistency, false)]
    [InlineData("client-none", CaseQueryCategoryType.ClientQuery, null, false)]
    [InlineData("misc-none", CaseQueryCategoryType.Miscellaneous, null, true)]
    [InlineData("misc-pav", CaseQueryCategoryType.Miscellaneous, CaseQueryCategory.Pav, false)]
    public void CategoryValidationEnforcesEachTypesAllowedCategories(
        string key, CaseQueryCategoryType type, CaseQueryCategory? category, bool allowed)
    {
        Assert.NotEmpty(key);
        Assert.Equal(allowed, CaseQueryRules.IsAllowedCategory(type, category));
        if (allowed)
        {
            CaseQueryRules.ValidateCategory(type, category);
        }
        else
        {
            Assert.Throws<ArgumentException>(() => CaseQueryRules.ValidateCategory(type, category));
        }
    }

    [Theory]
    [InlineData("open-active", true, false, true)]
    [InlineData("archived", true, true, false)]
    [InlineData("withdrawn", false, false, false)]
    public void CanChangeCategoryRequiresNonWithdrawnQueryOnNonArchivedCase(
        string key, bool notWithdrawn, bool archived, bool allowed)
    {
        Assert.NotEmpty(key);
        Assert.Equal(allowed, CaseQueryRules.CanChangeCategory(notWithdrawn, archived));
        if (allowed)
        {
            CaseQueryRules.RequireCanChangeCategory(notWithdrawn, archived);
        }
        else
        {
            Assert.Throws<InvalidOperationException>(() => CaseQueryRules.RequireCanChangeCategory(notWithdrawn, archived));
        }
    }

    [Theory]
    [InlineData("archived", true)]
    [InlineData("open", false)]
    public void RequireCanOpenRefusesUntilTheReportIsSentAndTheCaseIsNotArchived(string name, bool archived)
    {
        Assert.NotEmpty(name);
        Assert.Throws<InvalidOperationException>(() => CaseQueryRules.RequireCanOpen(reportIsSent: false, archived));
        if (archived)
        {
            Assert.Throws<InvalidOperationException>(() => CaseQueryRules.RequireCanOpen(reportIsSent: true, archived: true));
        }
        else
        {
            CaseQueryRules.RequireCanOpen(reportIsSent: true, archived: false);
        }
    }

    [Fact]
    public void WhatsAppSourceRequiresThatChannelAndCannotAlsoBeMail()
    {
        var source = Guid.NewGuid();
        var valid = new OpenCaseQueryRequest(
            CaseId, Actor, "wa-query", null, CaseQueryChannel.WhatsApp, "details",
            CaseQueryCategoryType.ClientQuery, CaseQueryCategory.Salvage) { WhatsAppMessageId = source };
        CaseQueryRules.ValidateOpen(valid);
        Assert.Throws<ArgumentException>(() => CaseQueryRules.ValidateOpen(valid with { Channel = CaseQueryChannel.Phone }));
        Assert.Throws<ArgumentException>(() => CaseQueryRules.ValidateOpen(valid with { WhatsAppMessageId = Guid.Empty }));
        Assert.Throws<ArgumentException>(() => CaseQueryRules.ValidateOpen(valid with { RetainedMessageId = Guid.NewGuid() }));
    }

    [Fact]
    public void AnUnknownChannelIsRefused()
    {
        var store = new QueryStore();
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new OpenCaseQuery(store).ExecuteAsync(
                new(CaseId, Actor, "bad-channel", null, (CaseQueryChannel)99, "A query.", CaseQueryCategoryType.Miscellaneous, null),
                default).GetAwaiter().GetResult());
        Assert.Null(store.Opened);
    }

    private sealed class QueryStore : ICaseWorkflowStore
    {
        public Task<CaseEditRequestRaised> RaiseRequestAsync(RaiseCaseEditRequestRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task AnswerRequestAsync(AnswerCaseEditRequestRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CaseEditRequestView> ReadRequestAsync(Guid caseId, ActionActor actor, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Guid OpenedId { get; } = Guid.NewGuid();
        public OpenCaseQueryRequest? Opened { get; private set; }
        public CaseQueryActRequest? Marked { get; private set; }
        public CaseQueryActRequest? Reopened { get; private set; }
        public AssignCaseQueryRequest? Assigned { get; private set; }
        public ChangeCaseQueryCategoryRequest? CategoryChanged { get; private set; }

        public Task<Guid> OpenQueryAsync(OpenCaseQueryRequest request, CancellationToken cancellationToken)
        {
            Opened = request;
            return Task.FromResult(OpenedId);
        }

        public Task<CaseWorkflowRecord> MarkQueryDoneAsync(CaseQueryActRequest request, CancellationToken cancellationToken)
        {
            Marked = request;
            return Task.FromResult(Record());
        }

        public Task<CaseWorkflowRecord> ReopenQueryAsync(CaseQueryActRequest request, CancellationToken cancellationToken)
        {
            Reopened = request;
            return Task.FromResult(Record());
        }

        public Task<CaseWorkflowRecord> AssignQueryAsync(AssignCaseQueryRequest request, CancellationToken cancellationToken)
        {
            Assigned = request;
            return Task.FromResult(Record());
        }

        public Task<CaseWorkflowRecord> ChangeQueryCategoryAsync(ChangeCaseQueryCategoryRequest request, CancellationToken cancellationToken)
        {
            CategoryChanged = request;
            return Task.FromResult(Record());
        }

        private static CaseWorkflowRecord Record() => new(
            CaseId, new(CaseId, "QDOS", 2026, 1, "QDOS260001"), CaseLifecycleState.ReportSent,
            null, null, null, null, null, null, null, 1);

        public Task<CaseWorkflowRecord?> GetAsync(Guid caseId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<Guid, Pegasus.Core.Workflow.CaseWorkflowRecord>> GetManyAsync(IReadOnlyCollection<Guid> caseIds, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyDictionary<Guid, Guid?>> GetAssignedEngineersAsync(IReadOnlyCollection<Guid> caseIds, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> HasOperationAsync(Guid caseId, string operationKey, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CaseEditLease> ClaimAsync(ClaimCaseEditLeaseRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CaseEditLease> HeartbeatAsync(HeartbeatCaseEditLeaseRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CaseEditLease?> ResumeAsync(ResumeCaseEditLeaseRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task ReleaseAsync(ReleaseCaseEditLeaseRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CaseWorkflowRecord> StartWorkAsync(CaseMutationRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CaseWorkflowRecord> HoldAsync(PutCaseOnHoldRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CaseWorkflowRecord> ReleaseHoldAsync(CaseMutationRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CaseWorkflowRecord> ReturnToReviewAsync(ReturnCaseToReviewRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CaseEngineerAssignment> AssignEngineerAsync(AssignCaseEngineerRequest request, CaseLifecycleState targetState, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CaseWorkflowRecord> RecordReportApprovalAsync(RecordCaseReportApprovalRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<LinkReportEvidenceResult> LinkReportEvidenceAsync(LinkReportEvidenceRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<MarkReportSentResult> MarkReportSentAsync(MarkReportSentRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<MarkReportSentResult?> FindMarkReportSentReplayAsync(MarkReportSentRequest request, CancellationToken cancellationToken) => Task.FromResult<MarkReportSentResult?>(null);
        public Task<CaseWorkflowRecord> UnlinkReportEvidenceAsync(UnlinkReportEvidenceRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CaseWorkflowRecord> CloseAsync(CloseCaseRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CaseWorkflowRecord> ReopenAsync(ReopenCaseRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CaseWorkflowRecord> ReturnToEngineerAsync(ReturnCaseToEngineerRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
