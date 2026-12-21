using Pegasus.Core.Cases;
using Pegasus.Core.Identity;

namespace Pegasus.Core.Tests.Cases;

public sealed class CaseAlertTests
{
    [Fact]
    public async Task RaisingTrimsTheWordsAndNamesTheMemberOfStaff()
    {
        var staffId = Guid.NewGuid();
        var store = new RecordingStore();

        await new RaiseCaseAlert(store, TimeProvider.System).ExecuteAsync(
            new(Guid.NewGuid(), ActionActor.Staff(staffId, [StaffRole.User]), "key", "  Hold the figures.  "),
            CancellationToken.None);

        Assert.Equal("Hold the figures.", store.RaisedText);
        Assert.Equal(CaseActivityActor.Staff(staffId), CaseActivityActor.Of(store.Actor!));
    }

    [Fact]
    public async Task TheAutomationActorRaisesAcknowledgesCancelsAndMarksUrgentLikeAMemberOfStaff()
    {
        var store = new RecordingStore();
        var actor = ActionActor.Automation("automation-client");
        var caseId = Guid.NewGuid();
        var alertId = Guid.NewGuid();

        await new RaiseCaseAlert(store, TimeProvider.System).ExecuteAsync(
            new(caseId, actor, "raise", "  Ring the garage.  "), CancellationToken.None);
        await new AcknowledgeCaseAlert(store, TimeProvider.System).ExecuteAsync(
            new(caseId, alertId, actor, "ack"), CancellationToken.None);
        await new CancelCaseAlert(store, TimeProvider.System).ExecuteAsync(
            new(caseId, alertId, actor, "cancel"), CancellationToken.None);
        await new SetCaseUrgency(store, TimeProvider.System).ExecuteAsync(
            new(caseId, actor, "urgent", true, 3), CancellationToken.None);

        Assert.Equal("Ring the garage.", store.RaisedText);
        Assert.Equal("raise,acknowledge,cancel,urgency", string.Join(',', store.Acts));
        Assert.Equal(ActorKind.Automation, store.Actor?.Kind);
    }

    [Fact]
    public async Task ThePrincipalAndSystemActorsHoldNoCaseworkSoTheyTakeNoAlertOrUrgencyAct()
    {
        var store = new RecordingStore();
        var caseId = Guid.NewGuid();
        foreach (var actor in new[] { ActionActor.Principal(Guid.NewGuid()), ActionActor.SystemWorker("worker") })
        {
            await Assert.ThrowsAsync<StaffAuthorizationException>(() => new RaiseCaseAlert(store, TimeProvider.System)
                .ExecuteAsync(new(caseId, actor, "raise", "Words."), CancellationToken.None));
            await Assert.ThrowsAsync<StaffAuthorizationException>(() => new AcknowledgeCaseAlert(store, TimeProvider.System)
                .ExecuteAsync(new(caseId, Guid.NewGuid(), actor, "ack"), CancellationToken.None));
            await Assert.ThrowsAsync<StaffAuthorizationException>(() => new CancelCaseAlert(store, TimeProvider.System)
                .ExecuteAsync(new(caseId, Guid.NewGuid(), actor, "cancel"), CancellationToken.None));
            await Assert.ThrowsAsync<StaffAuthorizationException>(() => new SetCaseUrgency(store, TimeProvider.System)
                .ExecuteAsync(new(caseId, actor, "urgent", true, 1), CancellationToken.None));
        }

        Assert.Empty(store.Acts);
    }

    [Fact]
    public async Task AnActCarriesTheCaseAndTheOperationKeyCheckedBeforeTheStore()
    {
        var store = new RecordingStore();
        var actor = ActionActor.Automation("automation-client");

        await Assert.ThrowsAsync<ArgumentException>(() => new AcknowledgeCaseAlert(store, TimeProvider.System)
            .ExecuteAsync(new(Guid.Empty, Guid.NewGuid(), actor, "ack"), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => new CancelCaseAlert(store, TimeProvider.System)
            .ExecuteAsync(new(Guid.NewGuid(), Guid.NewGuid(), actor, " "), CancellationToken.None));

        Assert.Empty(store.Acts);
    }

    [Fact]
    public void AnActorIsIdentifiedByItsKindAndExactSubjectSoAClientShapedLikeAStaffIdIsNotThatPerson()
    {
        var id = Guid.NewGuid();
        var staff = CaseActivityActor.Of(ActionActor.Staff(id, [StaffRole.User]));
        var client = CaseActivityActor.Of(ActionActor.Automation(id.ToString("D")));

        Assert.Equal(CaseActivityActor.Staff(id), staff);
        Assert.NotEqual(staff, client);
        Assert.Equal(id, staff.StaffId);
        Assert.Null(client.StaffId);
        Assert.Equal(id.ToString("D"), staff.SubjectId);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(501)]
    public async Task WordsAreRequiredAndBounded(int length)
    {
        var store = new RecordingStore();

        await Assert.ThrowsAsync<ArgumentException>(() => new RaiseCaseAlert(store, TimeProvider.System).ExecuteAsync(
            new(Guid.NewGuid(), ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]), "key", new string('a', length)),
            CancellationToken.None));

        Assert.Null(store.RaisedText);
    }

    private sealed class RecordingStore : ICaseAlertStore, ICaseUrgencyStore
    {
        public string? RaisedText { get; private set; }

        public ActionActor? Actor { get; private set; }

        /// <summary>The acts that reached the store, in order.</summary>
        public List<string> Acts { get; } = [];

        public Task<Guid> RaiseAsync(
            RaiseCaseAlertRequest request, DateTimeOffset occurredAtUtc, CancellationToken cancellationToken)
        {
            RaisedText = request.Text;
            Actor = request.Actor;
            Acts.Add("raise");
            return Task.FromResult(Guid.NewGuid());
        }

        public Task AcknowledgeAsync(
            CaseAlertRequest request, DateTimeOffset occurredAtUtc, CancellationToken cancellationToken)
        {
            Actor = request.Actor;
            Acts.Add("acknowledge");
            return Task.CompletedTask;
        }

        public Task CancelAsync(
            CaseAlertRequest request, DateTimeOffset occurredAtUtc, CancellationToken cancellationToken)
        {
            Actor = request.Actor;
            Acts.Add("cancel");
            return Task.CompletedTask;
        }

        public Task<CaseAlertList> ListAsync(Guid caseId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlySet<Guid>> FindUrgentAsync(IReadOnlyCollection<Guid> caseIds, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task SetAsync(SetCaseUrgencyRequest request, DateTimeOffset occurredAtUtc, CancellationToken cancellationToken)
        {
            Actor = request.Actor;
            Acts.Add("urgency");
            return Task.CompletedTask;
        }
    }
}
