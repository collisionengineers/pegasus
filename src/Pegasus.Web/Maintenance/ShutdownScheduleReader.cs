using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.Web.Maintenance;

internal enum ShutdownPhase
{
    None,
    Countdown,
    Maintenance,
    Unavailable
}

internal readonly record struct ShutdownSnapshot(
    ShutdownPhase Phase,
    Guid ReleaseId = default,
    long RemainingMilliseconds = 0,
    long DurationMilliseconds = 0,
    long UntilStartMilliseconds = 0);

internal readonly record struct ShutdownScheduleRow(
    Guid ReleaseId,
    long RemainingMilliseconds,
    long DurationMilliseconds,
    long UntilStartMilliseconds);

/// <summary>
/// Single cached reader for <c>dbo.ShutdownSchedule</c>, shared by
/// <see cref="ShutdownStatus"/> and <see cref="MaintenanceGate"/>.
/// </summary>
/// <remarks>
/// Caches each read for <see cref="CacheLifetime"/> (at most one SQL read every
/// 5 seconds per Web instance across all page requests and status polls) and
/// projects remaining time from the cached SQL clock sample using the host's
/// <see cref="TimeProvider"/>. On any SQL exception or timeout the reader fails
/// open, logs once until SQL recovers, and never throws to callers.
/// </remarks>
internal sealed partial class ShutdownScheduleReader : IDisposable
{
    /// <summary>
    /// Engineering bound past <c>EndsAt</c>: keeps the Down for maintenance
    /// page up if a release fails midway (so an unsmoked or broken site is not
    /// exposed), while ensuring a dead release workstation cannot lock staff
    /// out of a healthy site indefinitely. Shared with
    /// <c>scripts/Invoke-Release.ps1</c>'s stale-row reclaim.
    /// </summary>
    public const int SafetyCeilingMinutes = 60;

    /// <summary>At most one SQL read every five seconds per Web instance.</summary>
    public static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(2);
    private const string CacheKey = "maintenance:shutdown-schedule";

    private readonly Func<CancellationToken, Task<ShutdownScheduleRow?>> readRow;
    private readonly IMemoryCache cache;
    private readonly TimeProvider timeProvider;
    private readonly ILogger<ShutdownScheduleReader> logger;
    private readonly SemaphoreSlim gate = new(1, 1);
    private int failureLogged;

    [ActivatorUtilitiesConstructor]
    public ShutdownScheduleReader(
        IDbContextFactory<PegasusDbContext> factory,
        IMemoryCache cache,
        TimeProvider timeProvider,
        ILogger<ShutdownScheduleReader> logger)
        : this(ct => ReadFromSqlAsync(factory, ct), cache, timeProvider, logger)
    {
    }

    internal ShutdownScheduleReader(
        Func<CancellationToken, Task<ShutdownScheduleRow?>> readRow,
        IMemoryCache cache,
        TimeProvider timeProvider,
        ILogger<ShutdownScheduleReader> logger)
    {
        this.readRow = readRow ?? throw new ArgumentNullException(nameof(readRow));
        this.cache = cache ?? throw new ArgumentNullException(nameof(cache));
        this.timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<ShutdownSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        if (cache.TryGetValue(CacheKey, out CachedSchedule? cached) && cached is not null)
        {
            return Project(cached, timeProvider.GetUtcNow());
        }

        await gate.WaitAsync(cancellationToken);
        try
        {
            if (cache.TryGetValue(CacheKey, out cached) && cached is not null)
            {
                return Project(cached, timeProvider.GetUtcNow());
            }

            var now = timeProvider.GetUtcNow();
            CachedSchedule entry;
            using var timeout = new CancellationTokenSource(ReadTimeout, timeProvider);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            try
            {
                var row = await readRow(linked.Token);
                Volatile.Write(ref failureLogged, 0);
                entry = row is { } found
                    ? new CachedSchedule(
                        Unavailable: false,
                        HasRow: true,
                        found.ReleaseId,
                        found.RemainingMilliseconds,
                        found.DurationMilliseconds,
                        found.UntilStartMilliseconds,
                        now)
                    : new CachedSchedule(
                        Unavailable: false,
                        HasRow: false,
                        Guid.Empty,
                        0,
                        0,
                        0,
                        now);
            }
            catch (Exception exception) when (IsReadFailure(exception, cancellationToken))
            {
                if (Interlocked.Exchange(ref failureLogged, 1) == 0)
                {
                    LogScheduleReadFailed(logger, exception.GetType().Name);
                }

                entry = new CachedSchedule(
                    Unavailable: true,
                    HasRow: false,
                    Guid.Empty,
                    0,
                    0,
                    0,
                    now);
            }

            cache.Set(CacheKey, entry, CacheLifetime);
            return Project(entry, timeProvider.GetUtcNow());
        }
        finally
        {
            gate.Release();
        }
    }

    internal void Invalidate() => cache.Remove(CacheKey);

    public void Dispose() => gate.Dispose();

    private static ShutdownSnapshot Project(CachedSchedule entry, DateTimeOffset now)
    {
        if (entry.Unavailable)
        {
            return new(ShutdownPhase.Unavailable);
        }

        if (!entry.HasRow)
        {
            return new(ShutdownPhase.None);
        }

        var elapsedMilliseconds = Math.Max(0L, (long)(now - entry.ReadAtUtc).TotalMilliseconds);
        var remainingMilliseconds = entry.RemainingAtReadMilliseconds - elapsedMilliseconds;
        var untilStartMilliseconds = entry.UntilStartAtReadMilliseconds - elapsedMilliseconds;
        if (remainingMilliseconds > 0)
        {
            return new(
                ShutdownPhase.Countdown,
                entry.ReleaseId,
                remainingMilliseconds,
                entry.DurationMilliseconds,
                untilStartMilliseconds);
        }

        var ceilingMilliseconds = (long)SafetyCeilingMinutes * 60_000L;
        if (remainingMilliseconds + ceilingMilliseconds > 0)
        {
            return new(
                ShutdownPhase.Maintenance,
                entry.ReleaseId,
                0,
                entry.DurationMilliseconds,
                untilStartMilliseconds);
        }

        return new(ShutdownPhase.None);
    }

    private static bool IsReadFailure(Exception exception, CancellationToken callerToken) =>
        !(callerToken.IsCancellationRequested
            && (exception is OperationCanceledException || ClientAbort.IsCancellation(exception)));

    private static async Task<ShutdownScheduleRow?> ReadFromSqlAsync(
        IDbContextFactory<PegasusDbContext> factory,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var connection = db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken);
        }

        await using var command = connection.CreateCommand();
        command.CommandTimeout = Math.Max(1, (int)Math.Ceiling(ReadTimeout.TotalSeconds));
        command.CommandText = """
            DECLARE @now datetime2 = SYSUTCDATETIME();
            SELECT ReleaseId,
                   DATEDIFF_BIG(millisecond, @now, EndsAt),
                   DATEDIFF_BIG(millisecond, StartsAt, EndsAt),
                   DATEDIFF_BIG(millisecond, @now, StartsAt)
            FROM dbo.ShutdownSchedule
            WHERE Slot = 1
              AND DATEDIFF_BIG(millisecond, @now, DATEADD(minute, @ceilingMinutes, EndsAt)) > 0
            """;
        var ceiling = command.CreateParameter();
        ceiling.ParameterName = "@ceilingMinutes";
        ceiling.DbType = DbType.Int32;
        ceiling.Value = SafetyCeilingMinutes;
        command.Parameters.Add(ceiling);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new ShutdownScheduleRow(
            reader.GetGuid(0),
            reader.GetInt64(1),
            reader.GetInt64(2),
            reader.GetInt64(3));
    }

    // Never pass an Exception object here: infra/modules/platform.bicep's
    // application-exceptions alert counts logged exceptions, so a transient SQL
    // blip during a restart or busy spell must log a plain warning line only.
    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Shutdown schedule read failed ({ErrorType}); failing open until the database recovers.")]
    private static partial void LogScheduleReadFailed(ILogger logger, string errorType);

    private sealed record CachedSchedule(
        bool Unavailable,
        bool HasRow,
        Guid ReleaseId,
        long RemainingAtReadMilliseconds,
        long DurationMilliseconds,
        long UntilStartAtReadMilliseconds,
        DateTimeOffset ReadAtUtc);
}
