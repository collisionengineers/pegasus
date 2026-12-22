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
    private readonly SqlConnection connection;
    private readonly string resource;
    private readonly string name;

    private SqlSessionAppLock(SqlConnection connection, string resource, string name)
    {
        this.connection = connection;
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
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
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

            return new SqlSessionAppLock(connection, resource, name);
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
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "DECLARE @result int; EXEC @result = sys.sp_releaseapplock @Resource = @resource, @LockOwner = 'Session', @DbPrincipal = 'public'; SELECT @result;";
            Add(command, resource);
            var result = Convert.ToInt32(await command.ExecuteScalarAsync(CancellationToken.None), System.Globalization.CultureInfo.InvariantCulture);
            if (result < 0)
            {
                throw new InvalidOperationException($"Could not release the {name}.");
            }
        }
        finally
        {
            await connection.DisposeAsync();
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
