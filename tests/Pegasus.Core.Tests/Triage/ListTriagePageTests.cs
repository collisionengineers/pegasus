using Pegasus.Core;
using Pegasus.Core.Identity;
using Pegasus.Core.Triage;

namespace Pegasus.Core.Tests.Triage;

public sealed class ListTriagePageTests
{
    private static readonly DateTimeOffset Now =
        new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);

    private static ActionActor StaffActor() => ActionActor.Staff(
        Guid.Parse("11111111-1111-1111-1111-111111111111"),
        [StaffRole.Engineer]);

    [Fact]
    public async Task TheFirstPageAsksForNoPositionAndMintsTheNextCursor()
    {
        var queries = new RecordingQueries(
            new(
                [Summary("t.QDOS26001", Now), Summary("t.QDOS26002", Now.AddMinutes(-1))],
                new(Now.AddMinutes(-1), Guid.Parse("22222222-2222-2222-2222-222222222222"))));
        var protector = new FakeCursorProtector();
        var page = await new ListTriagePage(queries, protector).ExecuteAsync(
            new(StaffActor(), TriageState.Open, Cursor: null, Limit: 2));

        Assert.Null(queries.LastPosition);
        Assert.Equal(2, queries.LastLimit);
        Assert.Equal(new[] { TriageState.Open }, queries.LastStates);
        Assert.Equal(2, page.Items.Count);
        Assert.NotNull(page.NextCursor);
    }

    [Fact]
    public async Task TheReturnedCursorDecodesBackToTheExactPositionItWasMintedFrom()
    {
        var id = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var position = new TriageListPosition(Now.AddMinutes(-1), id);
        var queries = new RecordingQueries(new([Summary("t.QDOS26001", Now)], position));
        var protector = new FakeCursorProtector();
        var useCase = new ListTriagePage(queries, protector);
        var first = await useCase.ExecuteAsync(new(StaffActor(), null, null, 1));

        queries.Next = new([Summary("t.QDOS26002", Now.AddMinutes(-1))], null);
        var second = await useCase.ExecuteAsync(new(StaffActor(), null, first.NextCursor, 1));

        Assert.Equal(position, queries.LastPosition);
        Assert.Null(second.NextCursor);
    }

    [Fact]
    public async Task ACursorFromAnotherFilterActorOrOrderIsRefused()
    {
        var queries = new RecordingQueries(
            new(
                [Summary("t.QDOS26001", Now)],
                new(Now, Guid.Parse("22222222-2222-2222-2222-222222222222"))));
        var protector = new FakeCursorProtector();
        var useCase = new ListTriagePage(queries, protector);
        var open = await useCase.ExecuteAsync(new(StaffActor(), TriageState.Open, null, 1));

        // The same cursor, presented against a different state filter and
        // against a different actor. Both are a different scope.
        await Assert.ThrowsAsync<CursorRejectedException>(() =>
            useCase.ExecuteAsync(new(StaffActor(), TriageState.Completed, open.NextCursor, 1)));
        await Assert.ThrowsAsync<CursorRejectedException>(() =>
            useCase.ExecuteAsync(new(
                ActionActor.Staff(
                    Guid.Parse("33333333-3333-3333-3333-333333333333"),
                    [StaffRole.Engineer]),
                TriageState.Open,
                open.NextCursor,
                1)));
    }

    [Fact]
    public async Task AReferenceFilterIsTrimmedPassedToTheStoreAndBindsTheCursor()
    {
        var queries = new RecordingQueries(
            new(
                [Summary("t.QDOS26001", Now)],
                new(Now, Guid.Parse("22222222-2222-2222-2222-222222222222"))));
        var useCase = new ListTriagePage(queries, new FakeCursorProtector());

        var first = await useCase.ExecuteAsync(new(StaffActor(), null, null, 1, " t.QDOS26001 "));
        Assert.Equal("t.QDOS26001", queries.LastReference);

        // A cursor minted for one reference is refused for another and for none.
        await Assert.ThrowsAsync<CursorRejectedException>(() =>
            useCase.ExecuteAsync(new(StaffActor(), null, first.NextCursor, 1, "t.QDOS26002")));
        await Assert.ThrowsAsync<CursorRejectedException>(() =>
            useCase.ExecuteAsync(new(StaffActor(), null, first.NextCursor, 1)));
        await useCase.ExecuteAsync(new(StaffActor(), null, first.NextCursor, 1, "t.QDOS26001"));
        await useCase.ExecuteAsync(new(StaffActor(), null, null, 1, "  "));
        Assert.Null(queries.LastReference);
    }

    [Fact]
    public async Task TheActiveFilterIsTheTriageTabsStatesAndBindsTheCursorBothWays()
    {
        var queries = new RecordingQueries(
            new(
                [Summary("t.QDOS26001", Now)],
                new(Now, Guid.Parse("22222222-2222-2222-2222-222222222222"))));
        var useCase = new ListTriagePage(queries, new FakeCursorProtector());

        var active = await useCase.ExecuteAsync(new(StaffActor(), null, null, 1, ActiveOnly: true));
        Assert.Equal(TriageLifecycleRules.ActiveStates, queries.LastStates);
        Assert.DoesNotContain(TriageState.Completed, queries.LastStates!);
        Assert.DoesNotContain(TriageState.Cancelled, queries.LastStates!);

        // Active and one state together, and a cursor crossed between the two filters, are refused.
        await Assert.ThrowsAsync<ArgumentException>(() =>
            useCase.ExecuteAsync(new(StaffActor(), TriageState.Open, null, 1, ActiveOnly: true)));
        await Assert.ThrowsAsync<CursorRejectedException>(() =>
            useCase.ExecuteAsync(new(StaffActor(), null, active.NextCursor, 1)));
        var all = await useCase.ExecuteAsync(new(StaffActor(), null, null, 1));
        await Assert.ThrowsAsync<CursorRejectedException>(() =>
            useCase.ExecuteAsync(new(StaffActor(), null, all.NextCursor, 1, ActiveOnly: true)));
        await useCase.ExecuteAsync(new(StaffActor(), null, active.NextCursor, 1, ActiveOnly: true));
    }

    [Fact]
    public async Task ANonCaseworkActorAndAnUnsupportedLimitAreRefusedBeforeAnyRead()
    {
        var queries = new RecordingQueries(new([], null));
        var useCase = new ListTriagePage(queries, new FakeCursorProtector());

        await Assert.ThrowsAsync<StaffAuthorizationException>(() =>
            useCase.ExecuteAsync(new(ActionActor.Principal(Guid.NewGuid()), null, null, 10)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            useCase.ExecuteAsync(new(StaffActor(), null, null, 0)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            useCase.ExecuteAsync(new(StaffActor(), null, null, CursorPaging.MaximumLimit + 1)));
        Assert.Equal(0, queries.Calls);
    }

    [Fact]
    public async Task ListAllReadsTheWholeStateOnceAfterTheSameChecksAsAPage()
    {
        TriageSummary[] all = [Summary("t.QDOS26001", Now), Summary("t.QDOS26002", Now.AddMinutes(-1))];
        var queries = new RecordingQueries(new([], null)) { All = all };
        var useCase = new ListTriage(queries);

        await Assert.ThrowsAsync<StaffAuthorizationException>(() =>
            useCase.ListAllAsync(ActionActor.Principal(Guid.NewGuid()), [TriageState.Open]));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            useCase.ListAllAsync(StaffActor(), [TriageState.Open, (TriageState)999]));
        Assert.Equal(0, queries.Calls);

        var listed = await useCase.ListAllAsync(StaffActor(), [TriageState.AwaitingInformation]);

        Assert.Equal(all, listed);
        Assert.Equal(1, queries.Calls);
        Assert.Equal(new[] { TriageState.AwaitingInformation }, queries.LastStates);
    }

    [Fact]
    public async Task AnOffsetPageReadsOnlyItsWindowAndReportsTheTotalItWasGiven()
    {
        TriageSummary[] window = [Summary("t.QDOS26003", Now)];
        var queries = new RecordingQueries(new([], null)) { Window = window };
        var useCase = new ListTriage(queries);

        var page = await useCase.ExecuteAsync(new(StaffActor(), [TriageState.Open], 51, 3, 25));

        Assert.Equal(window, page.Items);
        Assert.Equal(51, page.TotalCount);
        Assert.Equal(3, page.TotalPages);
        Assert.Equal((50, 25), queries.LastWindow);
        Assert.Equal(new[] { TriageState.Open }, queries.LastStates);
    }

    private static TriageSummary Summary(string reference, DateTimeOffset createdAtUtc) => new(
        Guid.NewGuid(),
        "AB12CDE",
        TriageState.Open,
        AssigneeId: null,
        LinkedInstructionCaseId: null,
        createdAtUtc,
        Version: 0,
        Reference: reference,
        PrincipalCode: "QDOS");

    private sealed class RecordingQueries(TriageListSlice next) : ITriageQueries
    {
        public TriageListSlice Next { get; set; } = next;

        public IReadOnlyList<TriageSummary> All { get; init; } = [];

        public int Calls { get; private set; }

        public TriageListPosition? LastPosition { get; private set; }

        public int LastLimit { get; private set; }

        public string? LastReference { get; private set; }

        public Task<TriageListSlice> ListPageAsync(
            IReadOnlyCollection<TriageState>? states,
            string? reference,
            TriageListPosition? after,
            int limit,
            CancellationToken cancellationToken)
        {
            Calls++;
            LastStates = states;
            LastReference = reference;
            LastPosition = after;
            LastLimit = limit;
            return Task.FromResult(Next);
        }

        public IReadOnlyCollection<TriageState>? LastStates { get; private set; }

        public IReadOnlyList<TriageSummary> Window { get; init; } = [];

        public (int Skip, int Take) LastWindow { get; private set; }

        public Task<IReadOnlyList<TriageSummary>> ListWindowAsync(
            IReadOnlyCollection<TriageState>? states,
            int skip,
            int take,
            CancellationToken cancellationToken)
        {
            LastStates = states;
            LastWindow = (skip, take);
            return Task.FromResult(Window);
        }

        public Task<IReadOnlyList<TriageSummary>> ListAsync(
            IReadOnlyCollection<TriageState>? states,
            CancellationToken cancellationToken)
        {
            Calls++;
            LastStates = states;
            return Task.FromResult(All);
        }

        public Task<int> CountAsync(IReadOnlyCollection<TriageState>? states, CancellationToken cancellationToken) =>
            Task.FromResult(0);

        public Task<TriageRecord?> GetRecordAsync(Guid caseId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<TriageDetail?> GetAsync(Guid caseId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<TriageSummary?> GetByOriginReceiptAsync(
            Guid originReceiptId,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    /// <summary>
    /// Stands in for the host's data-protection protector: it keeps the scope
    /// beside the payload so a cursor presented under a different scope is
    /// refused exactly as the real one refuses a failed unprotect.
    /// </summary>
    private sealed class FakeCursorProtector : ICursorProtector
    {
        private readonly Dictionary<string, (string Scope, string SortKey, Guid Id)> issued = [];

        public string Protect(string scope, string sortKey, Guid id)
        {
            var cursor = $"cursor-{issued.Count + 1}";
            issued[cursor] = (scope, sortKey, id);
            return cursor;
        }

        public (string SortKey, Guid Id) Unprotect(string cursor, string scope)
        {
            if (!issued.TryGetValue(cursor, out var payload)
                || !string.Equals(payload.Scope, scope, StringComparison.Ordinal))
            {
                throw new CursorRejectedException();
            }

            return (payload.SortKey, payload.Id);
        }
    }
}
