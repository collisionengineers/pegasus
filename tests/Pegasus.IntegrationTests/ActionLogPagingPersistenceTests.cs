using System.Data.SqlTypes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Operations;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

[Trait("Category", "SqlServer")]
public sealed class ActionLogPagingPersistenceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PersonFilterPagesBothSourcesInOrderWithEachBranchBounded(bool oldestFirst)
    {
        var counter = new SqlStatementCounter();
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureDatabase: options => options.AddInterceptors(counter));
        const string actor = "fixture-person";
        var start = new DateTimeOffset(2031, 6, 1, 10, 0, 0, TimeSpan.Zero);
        var expected = new List<(Guid Id, DateTimeOffset At)>();
        await using (var db = await database.CreateContextAsync())
        {
            for (var index = 0; index < 6; index++)
            {
                var id = Guid.Parse($"00000000-0000-0000-0000-{index * 2 + 1:000000000000}");
                var at = index == 0 ? start.AddSeconds(30) : start;
                expected.Add((id, at));
                db.ActionHistory.Add(new ActionHistoryEntity
                {
                    Id = id, AggregateType = "Case", AggregateId = $"case-{index}", EventKind = "case_saved",
                    ActorKind = "Staff", ActorSubjectId = actor, ActorRolesJson = "[]", OccurredAtUtc = at,
                    Outcome = "Succeeded", CorrelationId = $"action-{index}"
                });
            }
            for (var index = 0; index < 5; index++)
            {
                var id = Guid.Parse($"00000000-0000-0000-0000-{index * 2 + 2:000000000000}");
                var at = index == 4 ? start.AddSeconds(-30) : start;
                expected.Add((id, at));
                db.SecurityEvents.Add(new SecurityEventEntity
                {
                    Id = id, Type = "SignInFailed", Outcome = "Denied", OccurredAtUtc = at,
                    SubjectId = index % 2 == 0 ? actor : "fixture-target",
                    ActorSubjectId = index % 2 == 0 ? "fixture-operator" : actor,
                    ActorKind = "Staff", CorrelationId = $"security-{index}"
                });
            }
            db.ActionHistory.Add(new ActionHistoryEntity
            {
                Id = Guid.NewGuid(), AggregateType = "Case", AggregateId = "unrelated", EventKind = "case_saved",
                ActorKind = "Staff", ActorSubjectId = "another-person", ActorRolesJson = "[]", OccurredAtUtc = start,
                Outcome = "Succeeded", CorrelationId = "unrelated"
            });
            db.SecurityEvents.Add(new SecurityEventEntity
            {
                Id = Guid.NewGuid(), Type = "SignInFailed", Outcome = "Denied", OccurredAtUtc = start,
                SubjectId = "other-target", ActorSubjectId = "other-actor", ActorKind = "Staff", CorrelationId = "unrelated-security"
            });
            await db.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<IActionLogQueries>();
        var filter = new ActionLogFilter(start.AddMinutes(-1), start.AddHours(1), null, null, actor,
            null, null, null, null, OldestFirst: oldestFirst, PageSize: 4);
        var actual = new List<Guid>();
        for (var page = 1; page <= 3; page++)
        {
            counter.Reset();
            var result = await queries.ListAsync(filter with { Page = page }, default);
            actual.AddRange(result.Rows.Select(row => row.Id));
            Assert.Equal(page < 3, result.HasMore);
            var sql = Assert.Single(counter.ReaderStatements, statement =>
                statement.Contains("[ActionHistory]", StringComparison.Ordinal)
                && statement.Contains("[SecurityEvents]", StringComparison.Ordinal));
            var union = sql.IndexOf("UNION ALL", StringComparison.OrdinalIgnoreCase);
            Assert.True(union > 0, sql);
            Assert.Contains("TOP(", sql[..union], StringComparison.OrdinalIgnoreCase);
            Assert.Contains("TOP(", sql[union..], StringComparison.OrdinalIgnoreCase);
        }
        var ordered = oldestFirst
            ? expected.OrderBy(item => item.At).ThenBy(item => new SqlGuid(item.Id))
            : expected.OrderByDescending(item => item.At).ThenByDescending(item => new SqlGuid(item.Id));
        Assert.Equal(ordered.Select(item => item.Id), actual);
    }

    /// <summary>
    /// A text search finds the text in any shown column of either source, as
    /// typed and in any case, and nowhere else; it pages both together, newest
    /// first, and reads the action history from the index that holds them.
    /// </summary>
    [Fact]
    public async Task ATextSearchFindsEveryMatchingColumnOfBothSourcesAndNothingElse()
    {
        var counter = new SqlStatementCounter();
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureDatabase: options => options.AddInterceptors(counter));
        const string text = "needle_50%[\\";
        const string found = "x-NEEDLE_50%[\\-y";
        // The same text with its two wildcard characters replaced: a match
        // only if the search read them as wildcards.
        const string wildcard = "x-needleA50B[\\-y";
        var start = new DateTimeOffset(2031, 6, 1, 10, 0, 0, TimeSpan.Zero);
        var expected = new List<Guid>();
        var accentedId = Guid.NewGuid();
        var boundaryId = Guid.NewGuid();

        ActionHistoryEntity ActionAt(int minute, Action<ActionHistoryEntity>? change = null)
        {
            var item = new ActionHistoryEntity
            {
                Id = Guid.NewGuid(), AggregateType = "Case", AggregateId = "case", EventKind = "case_saved",
                ActorKind = "Staff", ActorSubjectId = "person", ActorRolesJson = "[]",
                OccurredAtUtc = start.AddMinutes(minute), Outcome = "Succeeded", CorrelationId = "correlation"
            };
            change?.Invoke(item);
            return item;
        }

        SecurityEventEntity SecurityAt(int minute, Action<SecurityEventEntity>? change = null)
        {
            var item = new SecurityEventEntity
            {
                Id = Guid.NewGuid(), Type = "SignInFailed", Outcome = "Denied", SubjectId = "subject",
                OccurredAtUtc = start.AddMinutes(minute), CorrelationId = "correlation"
            };
            change?.Invoke(item);
            return item;
        }

        await using (var db = await database.CreateContextAsync())
        {
            ActionHistoryEntity[] actions =
            [
                ActionAt(1, item => item.AggregateType = found),
                ActionAt(3, item => item.AggregateId = found),
                ActionAt(5, item => item.EventKind = found),
                ActionAt(7, item => item.ActorSubjectId = found),
                ActionAt(9, item => item.Outcome = found),
                ActionAt(11, item => item.CorrelationId = found)
            ];
            SecurityEventEntity[] events =
            [
                SecurityAt(2, item => item.Type = found),
                SecurityAt(4, item => item.SubjectId = found),
                SecurityAt(6, item => item.Outcome = found),
                SecurityAt(8, item => item.CorrelationId = found),
                SecurityAt(10, item => item.ReasonCode = found),
                SecurityAt(12, item => item.ActorSubjectId = found)
            ];
            expected.AddRange(actions.Select(item => (item.Id, item.OccurredAtUtc))
                .Concat(events.Select(item => (item.Id, item.OccurredAtUtc)))
                .OrderByDescending(item => item.OccurredAtUtc)
                .Select(item => item.Id));
            db.ActionHistory.AddRange(actions);
            db.SecurityEvents.AddRange(events);
            db.ActionHistory.AddRange(
                ActionAt(1),
                ActionAt(13, item => { item.Id = accentedId; item.AggregateId = "café-plain"; }),
                ActionAt(14, item => { item.Id = boundaryId; item.AggregateType = "leftpart"; item.AggregateId = "rightpart"; }),
                ActionAt(2, item => item.AggregateId = wildcard),
                ActionAt(3, item => item.Reason = found),
                ActionAt(4, item => item.AfterJson = found),
                ActionAt(5, item =>
                {
                    item.AggregateId = found;
                    item.EventKind = EfRepairSpecificationStore.SourceHashReplayEventType;
                }),
                ActionAt(-1, item => item.AggregateId = found),
                ActionAt(60, item => item.AggregateId = found));
            db.SecurityEvents.AddRange(
                SecurityAt(1),
                SecurityAt(2, item => item.SubjectId = wildcard),
                SecurityAt(-1, item => item.SubjectId = found),
                SecurityAt(60, item => item.SubjectId = found));
            await db.SaveChangesAsync();
        }

        await using var scope = database.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<IActionLogQueries>();
        var filter = new ActionLogFilter(start, start.AddHours(1), text, null, null,
            null, null, null, null, PageSize: 5);
        const string hint = "WITH (INDEX([IX_ActionHistory_ActorSubjectId_OccurredAtUtc_Id]))";
        counter.Reset();
        var actual = new List<Guid>();
        for (var page = 1; page <= 3; page++)
        {
            var result = await queries.ListAsync(filter with { Page = page }, default);
            actual.AddRange(result.Rows.Select(row => row.Id));
            Assert.Equal(page < 3, result.HasMore);
        }

        Assert.Equal(expected, actual);
        Assert.All(LogReads(), sql => Assert.Contains(hint, sql, StringComparison.Ordinal));
        Assert.All(LogReads(), sql => Assert.Contains("COLLATE Latin1_General_100_BIN2", sql, StringComparison.Ordinal));

        // Compare the action-history branch against the original six LIKEs for
        // each stored column, escaped punctuation, mixed case, and a boundary.
        await using (var db = await database.CreateContextAsync())
        {
            var actionIds = await db.ActionHistory.Select(item => item.Id).ToArrayAsync();
            string[] terms = [text, "nEeDlE", "leftpartrightpart", "plain", "café", "cafe"];
            foreach (var term in terms)
            {
                var oldMatches = await db.ActionHistory.AsNoTracking().Where(item =>
                        item.OccurredAtUtc >= start && item.OccurredAtUtc < start.AddHours(1)
                        && item.EventKind != EfRepairSpecificationStore.SourceHashReplayEventType
                        && (item.AggregateType.Contains(term) || item.AggregateId.Contains(term)
                            || item.EventKind.Contains(term) || item.ActorSubjectId.Contains(term)
                            || item.Outcome.Contains(term) || item.CorrelationId.Contains(term)))
                    .Select(item => item.Id).ToArrayAsync();
                counter.Reset();
                var current = await queries.ListAsync(filter with { SearchText = term, PageSize = 100 }, default);
                var currentActionIds = current.Rows.Select(row => row.Id).Where(actionIds.Contains).Order().ToArray();
                Assert.Equal(oldMatches.Order(), currentActionIds);
                if (term == "leftpartrightpart") { Assert.DoesNotContain(boundaryId, currentActionIds); }
                if (term is "plain" or "café") { Assert.Contains(accentedId, currentActionIds); }
                if (term == "cafe") { Assert.DoesNotContain(accentedId, currentActionIds); }
                if (term == "café")
                {
                    Assert.All(LogReads(), sql => Assert.DoesNotContain("COLLATE Latin1_General_100_BIN2", sql, StringComparison.Ordinal));
                }
            }
        }

        var oldest = await queries.ListAsync(filter with { OldestFirst = true, PageSize = 50 }, default);
        Assert.Equal(expected.AsEnumerable().Reverse(), oldest.Rows.Select(row => row.Id));

        // A record filter seeks its own index, and finds the same rows.
        counter.Reset();
        var record = await queries.ListAsync(filter with { Record = found }, default);
        Assert.Equal(2, record.Rows.Count);
        Assert.All(record.Rows, row => Assert.Equal(found, row.Reference));
        Assert.All(LogReads(), sql => Assert.DoesNotContain(hint, sql, StringComparison.Ordinal));

        string[] LogReads()
        {
            var reads = counter.ReaderStatements
                .Where(sql => sql.Contains("[ActionHistory]", StringComparison.Ordinal)).ToArray();
            Assert.NotEmpty(reads);
            return reads;
        }
    }
}
