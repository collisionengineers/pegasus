using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// Logs SQL Server's deadlock-victim error (1205), once per failure. SQL
/// Server's deadlock graph is not available to the app, so this is the
/// evidence that names the lock pair the next time one recurs. A command that
/// fails as it starts is logged with its statement and how long it ran. A save
/// that fails while its results are read raises no command event, so it is
/// logged from the save's own failure, with the tables it was writing. It
/// changes nothing else: the exception still reaches the caller, and nothing
/// is retried here.
/// </summary>
public sealed partial class DeadlockLoggingInterceptor : DbCommandInterceptor, ISaveChangesInterceptor
{
    private const int DeadlockVictim = 1205;

    /// <summary>How many tables a save's line names; the line gives the full count.</summary>
    private const int MaximumTables = 20;

    /// <summary>Marks an exception already logged: a command's failure also fails its save.</summary>
    private const string LoggedKey = "Pegasus.DeadlockLogged";

    private readonly ILogger? logger;

    /// <summary>The instance both hosts register; it finds its logger on the failing context.</summary>
    public static DeadlockLoggingInterceptor Instance { get; } = new();

    /// <summary>Without a logger the interceptor finds one on the failing context.</summary>
    public DeadlockLoggingInterceptor(ILogger? logger = null) => this.logger = logger;

    public override void CommandFailed(DbCommand command, CommandErrorEventData eventData) =>
        LogCommand(command, eventData);

    public override Task CommandFailedAsync(
        DbCommand command,
        CommandErrorEventData eventData,
        CancellationToken cancellationToken = default)
    {
        LogCommand(command, eventData);
        return Task.CompletedTask;
    }

    public void SaveChangesFailed(DbContextErrorEventData eventData) => LogSave(eventData);

    public Task SaveChangesFailedAsync(
        DbContextErrorEventData eventData,
        CancellationToken cancellationToken = default)
    {
        LogSave(eventData);
        return Task.CompletedTask;
    }

    private void LogCommand(DbCommand command, CommandErrorEventData eventData)
    {
        if (eventData.Exception is SqlException { Number: DeadlockVictim })
        {
            LogOnce(
                eventData.Exception,
                eventData.Context,
                target => LogDeadlockVictim(target, eventData.Duration.TotalMilliseconds, command.CommandText));
        }
    }

    private void LogSave(DbContextErrorEventData eventData)
    {
        if (eventData.Context is { } context && StoreConcurrencyRetry.IsDeadlock(eventData.Exception))
        {
            LogOnce(eventData.Exception, context, target =>
            {
                var tables = TablesBeingSaved(context);
                var named = string.Join(", ", tables.Take(MaximumTables));
                LogDeadlockVictimSave(target, tables.Length, named);
            });
        }
    }

    private void LogOnce(Exception exception, DbContext? context, Action<ILogger> write)
    {
        try
        {
            for (var layer = exception; layer is not null; layer = layer.InnerException)
            {
                if (layer.Data.Contains(LoggedKey))
                {
                    return;
                }
            }

            var target = logger
                ?? context?.GetService<ILoggerFactory>().CreateLogger<DeadlockLoggingInterceptor>();
            if (target is not null)
            {
                write(target);
                exception.Data[LoggedKey] = true;
            }
        }
        catch (Exception)
        {
            // Diagnostics must never replace the deadlock the caller is about to see.
        }
    }

    private static string[] TablesBeingSaved(DbContext context) =>
    [
        .. context.ChangeTracker.Entries()
            .Where(entry => entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .Select(entry => entry.Metadata.GetTableName())
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
    ];

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "SQL deadlock victim (1205) after {ElapsedMs} ms running: {CommandText}")]
    private static partial void LogDeadlockVictim(ILogger logger, double elapsedMs, string commandText);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "SQL deadlock victim (1205) saving tables ({TableCount}): {Tables}")]
    private static partial void LogDeadlockVictimSave(ILogger logger, int tableCount, string tables);
}
