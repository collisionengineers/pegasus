using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// An exclusive session-scoped SQL Server application lock, held on its own
/// connection until disposed, so work outside a transaction can be coordinated.
/// A caller waits until the holder releases it or its token is cancelled.
/// </summary>
internal sealed class SqlSessionAppLock : IAsyncDisposable
{
    private readonly PegasusDbContext context;
    private readonly string resource;
    private readonly string name;

    private SqlSessionAppLock(PegasusDbContext context, string resource, string name)
    {
        this.context = context;
        this.resource = resource;
        this.name = name;
    }

    /// <summary>Takes the lock; <paramref name="name"/> says what it is in a failure.</summary>
    public static async Task<SqlSessionAppLock> AcquireAsync(
        IDbContextFactory<PegasusDbContext> contextFactory,
        string resource,
        string name,
        CancellationToken cancellationToken)
    {
        var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        try
        {
            await context.Database.OpenConnectionAsync(cancellationToken);
            await using var command = context.Database.GetDbConnection().CreateCommand();
            command.CommandTimeout = 0;
            command.CommandText = "DECLARE @result int; EXEC @result = sys.sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Session', @DbPrincipal = 'public'; SELECT @result;";
            Add(command, resource);
            var result = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture);
            if (result < 0)
            {
                throw new InvalidOperationException($"Could not acquire the {name}.");
            }

            return new SqlSessionAppLock(context, resource, name);
        }
        catch
        {
            // A cancelled acquire can have reached SQL before its response was lost.
            // Discard the physical session rather than returning a possible lock to the pool.
            if (context.Database.GetDbConnection() is SqlConnection connection)
            {
                SqlConnection.ClearPool(connection);
            }
            await context.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await using var command = context.Database.GetDbConnection().CreateCommand();
            command.CommandText = "DECLARE @result int; EXEC @result = sys.sp_releaseapplock @Resource = @resource, @LockOwner = 'Session', @DbPrincipal = 'public'; SELECT @result;";
            Add(command, resource);
            var result = Convert.ToInt32(await command.ExecuteScalarAsync(CancellationToken.None), System.Globalization.CultureInfo.InvariantCulture);
            if (result < 0)
            {
                throw new InvalidOperationException($"Could not release the {name}.");
            }
        }
        catch
        {
            if (context.Database.GetDbConnection() is SqlConnection connection)
            {
                SqlConnection.ClearPool(connection);
            }
            throw;
        }
        finally
        {
            await context.DisposeAsync();
        }
    }

    private static void Add(System.Data.Common.DbCommand command, string resource)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@resource";
        parameter.Value = resource;
        command.Parameters.Add(parameter);
    }
}
