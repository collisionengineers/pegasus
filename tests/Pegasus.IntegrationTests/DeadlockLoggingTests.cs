using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// What a lost save logs through the configuration both hosts share, against a
/// real database: Entity Framework reports a deadlock differently when the
/// command fails as it starts and when it fails while the results are read.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class DeadlockLoggingTests
{
    /// <summary>
    /// Six updates go as one command. The first five return their results and
    /// the sixth waits for a row a rival holds, while the rival waits for a row
    /// this transaction holds. The save has the lower priority, so SQL Server
    /// always ends the save.
    /// </summary>
    [Fact]
    public async Task ASaveThatLosesARealDeadlockAfterItsFirstResultIsLoggedOnceWithItsTable()
    {
        await using var database = await CreateDatabaseAsync();
        using var log = new DeadlockLog();
        using var loggers = new LoggerFactory([log]);
        await using var context = CreateContext(database, loggers);
        var rows = await context.Rows.OrderBy(row => row.Id).ToListAsync();
        await using var transaction = await context.Database.BeginTransactionAsync();
        await context.Database.ExecuteSqlRawAsync(
            "SET DEADLOCK_PRIORITY LOW; UPDATE DeadlockProbes SET Value = 1 WHERE Id = 7;");
        await using var rival = database.CreateConnection();
        await rival.OpenAsync();
        await using var rivalTransaction = (SqlTransaction)await rival.BeginTransactionAsync();
        await using (var hold = new SqlCommand(
            "UPDATE DeadlockProbes SET Value = 2 WHERE Id = 6;", rival, rivalTransaction))
        {
            await hold.ExecuteNonQueryAsync();
        }

        foreach (var row in rows.Where(item => item.Id <= 6))
        {
            row.Value = 1;
        }
        var saving = context.SaveChangesAsync();
        await using (var cross = new SqlCommand(
            "UPDATE DeadlockProbes SET Value = 2 WHERE Id = 7;", rival, rivalTransaction))
        {
            await cross.ExecuteNonQueryAsync();
        }

        var lost = await Assert.ThrowsAsync<DbUpdateException>(() => saving);
        Assert.Equal(1205, Assert.IsType<SqlException>(lost.GetBaseException()).Number);
        Assert.Equal(
            "SQL deadlock victim (1205) saving tables (1): DeadlockProbes",
            Assert.Single(log.Lines));
    }

    [Fact]
    public async Task ASaveWhoseCommandLosesADeadlockAsItStartsIsLoggedOnceWithItsStatement()
    {
        await using var database = await CreateDatabaseAsync();
        using var log = new DeadlockLog();
        using var loggers = new LoggerFactory([log]);
        var deadlock = new DeadlockOnceCommandInterceptor("UPDATE [DeadlockProbes]") { Armed = true };
        await using var context = CreateContext(database, loggers, deadlock);
        var row = await context.Rows.SingleAsync(item => item.Id == 1);
        await using var transaction = await context.Database.BeginTransactionAsync();
        row.Value = 1;

        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());

        Assert.Equal(1, deadlock.Thrown);
        Assert.Contains("UPDATE [DeadlockProbes]", Assert.Single(log.Lines), StringComparison.Ordinal);
    }

    private static async Task<LocalDbTestDatabase> CreateDatabaseAsync()
    {
        var database = await LocalDbTestDatabase.CreateAsync(migrate: false);
        await database.ExecuteAsync(
            "CREATE TABLE DeadlockProbes (Id int NOT NULL PRIMARY KEY, Value int NOT NULL); "
            + "INSERT INTO DeadlockProbes (Id, Value) VALUES (1, 0), (2, 0), (3, 0), (4, 0), (5, 0), (6, 0), (7, 0);");
        return database;
    }

    private static ProbeContext CreateContext(
        LocalDbTestDatabase database,
        ILoggerFactory loggers,
        DeadlockOnceCommandInterceptor? deadlock = null)
    {
        var options = new DbContextOptionsBuilder<ProbeContext>();
        // Production's connections have no MARS; the test databases' have.
        var connection = new SqlConnectionStringBuilder(database.ConnectionString)
        {
            MultipleActiveResultSets = false
        };
        PegasusSqlServer.Configure(options, connection.ConnectionString);
        options.UseLoggerFactory(loggers);
        if (deadlock is not null)
        {
            options.AddInterceptors(deadlock);
        }
        return new(options.Options);
    }

    private sealed class ProbeContext(DbContextOptions<ProbeContext> options) : DbContext(options)
    {
        public DbSet<ProbeRow> Rows => Set<ProbeRow>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<ProbeRow>().ToTable("DeadlockProbes").Property(row => row.Id).ValueGeneratedNever();
    }

    private sealed class ProbeRow
    {
        public int Id { get; set; }

        public int Value { get; set; }
    }

    /// <summary>Keeps the lines of the interceptor's own category.</summary>
    private sealed class DeadlockLog : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> lines = new();

        public IReadOnlyCollection<string> Lines => lines;

        public ILogger CreateLogger(string categoryName) =>
            new Recorder(categoryName == typeof(DeadlockLoggingInterceptor).FullName, lines);

        public void Dispose()
        {
        }

        private sealed class Recorder(bool records, ConcurrentQueue<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => records;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (records)
                {
                    lines.Enqueue(formatter(state, exception));
                }
            }
        }
    }
}
