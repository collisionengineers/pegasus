using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Pegasus.Core.Identity;
using Pegasus.Core.Operations;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

[Trait("Category", "SqlServer")]
public sealed class WorkCentreDismissalPersistenceTests
{
    private static readonly DateTimeOffset At = new(2031, 5, 1, 9, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// A later dismissal moves the record's instant on and records who; a
    /// dismissal that arrives with an earlier instant never moves it back.
    /// </summary>
    [Fact]
    public async Task ALaterDismissalMovesTheInstantOnAndAnEarlierOneNeverBack()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkCentreDismissalStore>();
        var recordId = Guid.NewGuid();
        var first = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var second = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

        await store.DismissAsync(recordId, At, first, CancellationToken.None);
        await store.DismissAsync(recordId, At.AddHours(1), second, CancellationToken.None);
        await store.DismissAsync(recordId, At.AddMinutes(30), first, CancellationToken.None);

        Assert.Equal(At.AddHours(1), (await store.ListAsync([recordId], CancellationToken.None))[recordId]);
        await using var context = await database.CreateContextAsync();
        Assert.Equal(
            second.SubjectId,
            context.Set<WorkCentreDismissalEntity>()
                .Single(item => item.RecordId == recordId).DismissedBySubjectId);
    }

    /// <summary>
    /// Dismissing a record that is already dismissed is ordinary: it moves the
    /// instant on only when later, and raises, catches and logs no database
    /// error on the way.
    /// </summary>
    [Fact]
    public async Task ReDismissingARecordWritesNoDatabaseErrorToTheLog()
    {
        var logs = new DatabaseErrorLogProvider();
        await using var database = await LocalDbTestDatabase.CreateAsync(configureServices: logs.AddTo);
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkCentreDismissalStore>();
        var recordId = Guid.NewGuid();
        var first = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var second = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var third = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

        await store.DismissAsync(recordId, At, first, CancellationToken.None);
        await store.DismissAsync(recordId, At, second, CancellationToken.None);
        await store.DismissAsync(recordId, At.AddMinutes(-5), second, CancellationToken.None);
        await store.DismissAsync(recordId, At.AddHours(1), third, CancellationToken.None);
        await store.DismissAsync(recordId, At.AddHours(1), first, CancellationToken.None);

        Assert.Empty(logs.Errors);
        await using var context = await database.CreateContextAsync();
        var row = Assert.Single(context.Set<WorkCentreDismissalEntity>().ToArray());
        Assert.Equal(At.AddHours(1), row.DismissedAtUtc);
        Assert.Equal(third.SubjectId, row.DismissedBySubjectId);
    }

    /// <summary>
    /// An equal instant is not later: the first dismissal's instant and actor
    /// stand.
    /// </summary>
    [Fact]
    public async Task AnEqualInstantChangesNeitherTheInstantNorTheActor()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkCentreDismissalStore>();
        var recordId = Guid.NewGuid();
        var first = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

        await store.DismissAsync(recordId, At, first, CancellationToken.None);
        await store.DismissAsync(recordId, At, ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]), CancellationToken.None);

        await using var context = await database.CreateContextAsync();
        var row = Assert.Single(context.Set<WorkCentreDismissalEntity>().ToArray());
        Assert.Equal(At, row.DismissedAtUtc);
        Assert.Equal(first.SubjectId, row.DismissedBySubjectId);
    }

    /// <summary>
    /// Eight dismissals of one record at once, none of which has yet found a
    /// row: one row, the latest instant with its actor, and no database error
    /// logged by the losers of the race.
    /// </summary>
    [Fact]
    public async Task ConcurrentDismissalsOfOneRecordLeaveOneRowAndLogNoError()
    {
        var logs = new DatabaseErrorLogProvider();
        await using var database = await LocalDbTestDatabase.CreateAsync(configureServices: logs.AddTo);
        var recordId = Guid.NewGuid();
        var actors = Enumerable.Range(0, 8)
            .Select(_ => ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]))
            .ToArray();

        await Task.WhenAll(Enumerable.Range(0, actors.Length).Select(async index =>
        {
            await using var scope = database.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IWorkCentreDismissalStore>()
                .DismissAsync(recordId, At.AddSeconds(index), actors[index], CancellationToken.None);
        }));

        Assert.Empty(logs.Errors);
        await using var context = await database.CreateContextAsync();
        var row = Assert.Single(context.Set<WorkCentreDismissalEntity>().ToArray());
        Assert.Equal(At.AddSeconds(7), row.DismissedAtUtc);
        Assert.Equal(actors[7].SubjectId, row.DismissedBySubjectId);
    }

    /// <summary>The same race when every dismissal carries one instant: one row, no error.</summary>
    [Fact]
    public async Task ConcurrentDismissalsAtOneInstantLeaveOneRowAndLogNoError()
    {
        var logs = new DatabaseErrorLogProvider();
        await using var database = await LocalDbTestDatabase.CreateAsync(configureServices: logs.AddTo);
        var recordId = Guid.NewGuid();
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            await using var scope = database.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IWorkCentreDismissalStore>()
                .DismissAsync(recordId, At, staff, CancellationToken.None);
        }));

        Assert.Empty(logs.Errors);
        await using var context = await database.CreateContextAsync();
        var row = Assert.Single(context.Set<WorkCentreDismissalEntity>().ToArray());
        Assert.Equal(At, row.DismissedAtUtc);
        Assert.Equal(staff.SubjectId, row.DismissedBySubjectId);
    }

    /// <summary>
    /// A bulk dismissal in several tabs at once: first dismissals of many
    /// different records, two callers each, on an empty table. None waits on
    /// another record's lock, none is chosen as a deadlock victim and none
    /// logs a database error; each record keeps its latest instant and actor.
    /// </summary>
    [Fact]
    public async Task ConcurrentFirstDismissalsOfManyDifferentRecordsLogNoErrorAndKeepEachLatest()
    {
        var logs = new DatabaseErrorLogProvider();
        await using var database = await LocalDbTestDatabase.CreateAsync(configureServices: logs.AddTo);
        var records = Enumerable.Range(0, 40).Select(_ => Guid.NewGuid()).ToArray();
        var early = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var late = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

        await Task.WhenAll(records.SelectMany((recordId, index) => new[]
        {
            DismissInOwnScopeAsync(database, recordId, At.AddSeconds(index), early),
            DismissInOwnScopeAsync(database, recordId, At.AddSeconds(index + 100), late),
        }));

        Assert.Empty(logs.Errors);
        await using var context = await database.CreateContextAsync();
        var rows = context.Set<WorkCentreDismissalEntity>().ToDictionary(item => item.RecordId);
        Assert.Equal(records.Length, rows.Count);
        for (var index = 0; index < records.Length; index++)
        {
            Assert.Equal(At.AddSeconds(index + 100), rows[records[index]].DismissedAtUtc);
            Assert.Equal(late.SubjectId, rows[records[index]].DismissedBySubjectId);
        }
    }

    private static async Task DismissInOwnScopeAsync(
        LocalDbTestDatabase database,
        Guid recordId,
        DateTimeOffset at,
        ActionActor actor)
    {
        await using var scope = database.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IWorkCentreDismissalStore>()
            .DismissAsync(recordId, at, actor, CancellationToken.None);
    }

    /// <summary>The Work Centre asks about every row at once: more records than SQL Server's parameter limit.</summary>
    [Fact]
    public async Task ListingReadsOnlyTheDismissedOfManyRecords()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkCentreDismissalStore>();
        var dismissed = Guid.NewGuid();
        await store.DismissAsync(dismissed, At, ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]), CancellationToken.None);
        var asked = Enumerable.Range(0, 2500).Select(_ => Guid.NewGuid()).Append(dismissed).ToArray();

        var read = await store.ListAsync(asked, CancellationToken.None);

        Assert.Equal(dismissed, Assert.Single(read).Key);
    }

    /// <summary>
    /// Every entry at Error or above that Entity Framework writes: a failed
    /// save or a failed command is logged there even when the caller catches
    /// the exception.
    /// </summary>
    private sealed class DatabaseErrorLogProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> errors = new();

        public IReadOnlyList<string> Errors => [.. errors];

        public void AddTo(IServiceCollection services)
        {
            services.AddLogging();
            services.AddSingleton<ILoggerProvider>(this);
        }

        public ILogger CreateLogger(string categoryName) =>
            new ErrorLogger(categoryName, errors);

        public void Dispose()
        {
        }

        private sealed class ErrorLogger(string category, ConcurrentQueue<string> errors) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (logLevel >= LogLevel.Error
                    && category.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal))
                {
                    errors.Enqueue(category + ": " + formatter(state, exception) + " " + exception?.GetBaseException().Message);
                }
            }
        }
    }
}
