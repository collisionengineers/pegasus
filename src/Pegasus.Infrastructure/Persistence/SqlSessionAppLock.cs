using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// An exclusive session-scoped SQL Server application lock, held on its own
/// connection until disposed, so work outside a transaction can be coordinated.
/// A caller waits until the holder releases it or its token is cancelled.
/// </summary>
internal sealed partial class SqlSessionAppLock : IAsyncDisposable
{
    private readonly SqlConnection connection;
    private readonly string resource;
    private readonly string name;
    private readonly ILogger logger;

    private SqlSessionAppLock(SqlConnection connection, string resource, string name, ILogger logger)
    {
        this.connection = connection;
        this.resource = resource;
        this.name = name;
        this.logger = logger;
    }

    /// <summary>Takes the lock; <paramref name="name"/> says what it is in a failure.</summary>
    public static async Task<SqlSessionAppLock> AcquireAsync(
        IDbContextFactory<PegasusDbContext> contextFactory,
        string resource,
        string name,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var logger = context.GetService<ILoggerFactory>().CreateLogger<SqlSessionAppLock>();
        var connectionString = new SqlConnectionStringBuilder(context.Database.GetConnectionString()) { Pooling = false };
        var connection = new SqlConnection(connectionString.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 0;
            command.CommandText = "DECLARE @result int; EXEC @result = sys.sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Session', @DbPrincipal = 'public'; SELECT @result;";
            Add(command, resource);
            var result = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture);
            if (result < 0)
            {
                throw new InvalidOperationException($"Could not acquire the {name}.");
            }

            return new SqlSessionAppLock(connection, resource, name, logger);
        }
        catch
        {
            // A cancelled acquire can have reached SQL before its response was lost.
            // This connection is not pooled, so disposing it ends that session alone.
            await connection.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        int? releaseResult = null;
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "DECLARE @result int; EXEC @result = sys.sp_releaseapplock @Resource = @resource, @LockOwner = 'Session', @DbPrincipal = 'public'; SELECT @result;";
            Add(command, resource);
            releaseResult = Convert.ToInt32(await command.ExecuteScalarAsync(CancellationToken.None), System.Globalization.CultureInfo.InvariantCulture);
            if (releaseResult < 0)
            {
                throw new InvalidOperationException($"Could not release the {name}.");
            }
        }
        catch (Exception exception)
        {
            try
            {
                LogReleaseFailure(logger, name, releaseResult, exception);
            }
            catch (Exception)
            {
                // Diagnostics must not replace the release failure.
            }
            throw;
        }
        finally
        {
            await connection.DisposeAsync();
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to release SQL session lock {LockName}; SQL result {SqlResult}.")]
    private static partial void LogReleaseFailure(ILogger logger, string lockName, int? sqlResult, Exception exception);

    private static void Add(System.Data.Common.DbCommand command, string resource)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@resource";
        parameter.Value = resource;
        command.Parameters.Add(parameter);
    }
}
