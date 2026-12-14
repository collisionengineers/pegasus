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
                var id = Guid.NewGuid();
                var at = start.AddMinutes(index * 2);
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
                var id = Guid.NewGuid();
                var at = start.AddMinutes(index * 2 + 1);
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
        var ordered = oldestFirst ? expected.OrderBy(item => item.At) : expected.OrderByDescending(item => item.At);
        Assert.Equal(ordered.Select(item => item.Id), actual);
    }
}
