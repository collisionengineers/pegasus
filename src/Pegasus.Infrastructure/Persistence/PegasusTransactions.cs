using System.Data;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The one owner of how a store opens its transaction: read
/// committed by default, serializable only where the store names it.
/// </summary>
internal static class PegasusTransactions
{
    /// <summary>
    /// Opens the default transaction. The level is always named, so a
    /// transaction never takes whatever level its session last set.
    /// </summary>
    public static Task<IDbContextTransaction> BeginReadCommittedAsync(
        this DatabaseFacade database,
        CancellationToken cancellationToken) =>
        database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

    /// <summary>
    /// Opens a serializable transaction: the override of the default, so its
    /// callers are the list of stores that take it.
    /// </summary>
    public static Task<IDbContextTransaction> BeginSerializableAsync(
        this DatabaseFacade database,
        CancellationToken cancellationToken) =>
        database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

    /// <summary>
    /// Acquires an exclusive transaction-scoped SQL Server application lock
    /// (<c>sp_getapplock</c>) released automatically on commit or rollback.
    /// </summary>
    public static async Task AcquireExclusiveAppLockAsync(
        this DatabaseFacade database,
        IDbContextTransaction transaction,
        string resource,
        string failureMessage,
        CancellationToken cancellationToken)
    {
        var connection = database.GetDbConnection();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction.GetDbTransaction();
        command.CommandTimeout = database.GetCommandTimeout() ?? command.CommandTimeout;
        command.CommandText = """
            DECLARE @result int;
            EXEC @result = sp_getapplock
                @Resource = @resource,
                @LockMode = 'Exclusive',
                @LockOwner = 'Transaction',
                @LockTimeout = @lockTimeout;
            SELECT @result;
            """;
        var resourceParameter = command.CreateParameter();
        resourceParameter.ParameterName = "@resource";
        resourceParameter.Value = resource;
        command.Parameters.Add(resourceParameter);
        var timeoutParameter = command.CreateParameter();
        timeoutParameter.ParameterName = "@lockTimeout";
        timeoutParameter.Value = checked(command.CommandTimeout * 1000);
        command.Parameters.Add(timeoutParameter);
        var result = Convert.ToInt32(
            await command.ExecuteScalarAsync(cancellationToken),
            CultureInfo.InvariantCulture);
        if (result < 0)
        {
            throw new InvalidOperationException(failureMessage);
        }
    }
}
