using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;

namespace Pegasus.Core.Tests.ImageIntake;

/// <summary>
/// The Vehicle images lookup by exact reference, registration or both: normalized, every state, one
/// keyset page at a time, with a cursor bound to the actor and the lookup.
/// </summary>
public sealed class FindImageIntakesByCursorTests
{
    private static readonly DateTimeOffset Now = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
    private static readonly ActionActor Client = ActionActor.Automation("pegasus-automation");

    [Fact]
    public async Task TheLookupIsNormalizedAndReadsOnePageOfEveryState()
    {
        var queries = new Intakes(Summaries(3));
        var find = new FindImageIntakesByCursor(queries, new RecordingCursorProtector());

        var byRegistration = await find.ExecuteAsync(Client, null, " ab12 cde ", null, 2, CancellationToken.None);
        var byReference = await find.ExecuteAsync(Client, " ab12cde-01 ", null, null, null, CancellationToken.None);

        Assert.Equal(2, byRegistration.Items.Count);
        Assert.NotNull(byRegistration.NextCursor);
        Assert.Equal((null, "AB12CDE", null, 2), queries.Finds[0]);
        Assert.Equal(("AB12CDE-01", null, null, CursorPaging.DefaultLimit), queries.Finds[1]);
        Assert.Null(byReference.NextCursor);
    }

    [Fact]
    public async Task ThePagesCoverEveryRecordOnceThroughTheTieOnTheInstant()
    {
        // Two records registered at the same instant must both be reached with a page size of one.
        var rows = new List<ImageIntakeSummary> { Summary(Now), Summary(Now), Summary(Now.AddMinutes(-1)) };
        var queries = new Intakes(rows);
        var find = new FindImageIntakesByCursor(queries, new RecordingCursorProtector());

        var seen = new List<Guid>();
        string? cursor = null;
        do
        {
            var page = await find.ExecuteAsync(Client, null, "AB12CDE", cursor, 1, CancellationToken.None);
            seen.AddRange(page.Items.Select(item => item.Id));
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        Assert.Equal(rows.Select(row => row.Id).Order(), seen.Order());
        Assert.Equal(seen.Count, seen.Distinct().Count());
    }

    [Fact]
    public async Task ACursorIsRefusedForAnotherLookupActorOrNoLookup()
    {
        var queries = new Intakes(Summaries(3));
        var find = new FindImageIntakesByCursor(queries, new RecordingCursorProtector());
        var first = await find.ExecuteAsync(Client, null, "AB12CDE", null, 1, CancellationToken.None);
        Assert.NotNull(first.NextCursor);

        await Assert.ThrowsAsync<CursorRejectedException>(() =>
            find.ExecuteAsync(Client, null, "XY34ZZZ", first.NextCursor, 1, CancellationToken.None));
        await Assert.ThrowsAsync<CursorRejectedException>(() =>
            find.ExecuteAsync(Client, "AB12CDE-01", null, first.NextCursor, 1, CancellationToken.None));
        await Assert.ThrowsAsync<CursorRejectedException>(() =>
            find.ExecuteAsync(ActionActor.Automation("another-client"), null, "AB12CDE", first.NextCursor, 1, CancellationToken.None));
        Assert.Single(queries.Finds);
    }

    [Fact]
    public async Task ReferenceAndRegistrationTogetherAreOneLookupWithItsOwnCursor()
    {
        var queries = new Intakes(Summaries(3));
        var find = new FindImageIntakesByCursor(queries, new RecordingCursorProtector());

        var both = await find.ExecuteAsync(Client, " ab12cde-01 ", " ab12 cde ", null, 1, CancellationToken.None);

        Assert.Equal(("AB12CDE-01", "AB12CDE", null, 1), Assert.Single(queries.Finds));
        Assert.NotNull(both.NextCursor);
        await Assert.ThrowsAsync<CursorRejectedException>(() =>
            find.ExecuteAsync(Client, null, "AB12CDE", both.NextCursor, 1, CancellationToken.None));
    }

    [Fact]
    public async Task NeitherAnUnusableRegistrationAndANonCaseworkActorAreRefusedBeforeAnyRead()
    {
        var queries = new Intakes(Summaries(1));
        var find = new FindImageIntakesByCursor(queries, new RecordingCursorProtector());

        await Assert.ThrowsAsync<ArgumentException>(() =>
            find.ExecuteAsync(Client, null, null, null, 1, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            find.ExecuteAsync(Client, null, "-- --", null, 1, CancellationToken.None));
        await Assert.ThrowsAsync<StaffAuthorizationException>(() =>
            find.ExecuteAsync(ActionActor.Principal(Guid.NewGuid()), null, "AB12CDE", null, 1, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            find.ExecuteAsync(Client, null, "AB12CDE", null, CursorPaging.MaximumLimit + 1, CancellationToken.None));
        Assert.Empty(queries.Finds);
    }

    private static List<ImageIntakeSummary> Summaries(int count) =>
        Enumerable.Range(0, count).Select(index => Summary(Now.AddMinutes(-index))).ToList();

    private static ImageIntakeSummary Summary(DateTimeOffset registeredAtUtc)
    {
        var id = Guid.NewGuid();
        return new(id, Guid.NewGuid(), $"AB12CDE-{id:N}", "AB12CDE", null, null, registeredAtUtc, null);
    }

    private sealed class Intakes(List<ImageIntakeSummary> rows) : IImageIntakeQueries
    {
        public List<ImageIntakeSummary> Rows { get; } = rows;

        public List<(string? Reference, string? Registration, KeysetPosition? After, int Limit)> Finds { get; } = [];

        public Task<KeysetPage<ImageIntakeSummary>> FindPageAsync(
            string? imageIntakeReference,
            string? normalizedVehicleRegistration,
            KeysetPosition? after,
            int limit,
            CancellationToken cancellationToken)
        {
            Finds.Add((imageIntakeReference, normalizedVehicleRegistration, after, limit));
            var rows = Rows
                .Where(row => after is not { } position
                    || row.RegisteredAtUtc < position.SortKey
                    || (row.RegisteredAtUtc == position.SortKey && row.Id.CompareTo(position.Id) < 0))
                .OrderByDescending(row => row.RegisteredAtUtc).ThenByDescending(row => row.Id)
                .ToArray();
            var items = rows.Take(limit).ToArray();
            return Task.FromResult(new KeysetPage<ImageIntakeSummary>(
                items,
                rows.Length > limit ? new(items[^1].RegisteredAtUtc, items[^1].Id) : null));
        }

        public Task<IReadOnlyList<ImageIntakeSummary>> ListAsync(
            bool? associated,
            ImageInitiatedCaseState? state,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyDictionary<Guid, IReadOnlyList<ImageIntakeImage>>> ListImagesAsync(
            IReadOnlyCollection<Guid> imageIntakeIds,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ImageIntakeDetail?> GetAsync(Guid id, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> ExistsAsync(Guid id, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ImageIntakeDetail?> GetByReferenceAsync(
            string imageIntakeReference,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ImageIntakeDetail?> GetByOriginReceiptAsync(
            Guid intakeReceiptId,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ImageIntakeRecord?> GetRecordByOriginReceiptAsync(
            Guid intakeReceiptId,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<ImageIntakeSummary>> ListForCaseAsync(
            Guid caseId,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<ImageIntakeSummary>> SearchByRegistrationAsync(
            string normalizedVehicleRegistration,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class RecordingCursorProtector : ICursorProtector
    {
        private readonly List<(string Scope, string SortKey, Guid Id, string Cursor)> issued = [];

        public List<(string Scope, string SortKey, Guid Id, string Cursor)> Protected { get; } = [];

        public string Protect(string scope, string sortKey, Guid id)
        {
            var cursor = Issue(scope, sortKey, id);
            Protected.Add((scope, sortKey, id, cursor));
            return cursor;
        }

        /// <summary>A cursor as a client might hold it, without counting as one this class minted.</summary>
        public string Issue(string scope, string sortKey, Guid id)
        {
            var cursor = $"cursor-{issued.Count + 1}";
            issued.Add((scope, sortKey, id, cursor));
            return cursor;
        }

        public (string SortKey, Guid Id) Unprotect(string cursor, string scope)
        {
            var match = issued.Find(item => string.Equals(item.Cursor, cursor, StringComparison.Ordinal));
            return match.Cursor is not null && string.Equals(match.Scope, scope, StringComparison.Ordinal)
                ? (match.SortKey, match.Id)
                : throw new CursorRejectedException();
        }
    }
}
