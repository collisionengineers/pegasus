using System.Data.Common;
using System.Reflection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Pegasus.IntegrationTests;

internal sealed class DeadlockOnceCommandInterceptor(string fragment) : DbCommandInterceptor
{
    private int thrown;
    public bool Armed { get; set; }
    public int Thrown => thrown;

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        ThrowOnce(command);
        return ValueTask.FromResult(result);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        ThrowOnce(command);
        return ValueTask.FromResult(result);
    }

    private void ThrowOnce(DbCommand command)
    {
        if (!Armed || !command.CommandText.Contains(fragment, StringComparison.Ordinal)
            || Interlocked.CompareExchange(ref thrown, 1, 0) != 0) return;
        throw Deadlock();
    }

    /// <summary>The error SQL Server gives the command it ends to break a deadlock.</summary>
    internal static SqlException Deadlock()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        Type[] parameters = [typeof(int), typeof(byte), typeof(byte), typeof(string), typeof(string), typeof(string), typeof(int), typeof(Exception)];
        var error = typeof(SqlError).GetConstructor(flags, binder: null, parameters, modifiers: null)!
            .Invoke([1205, (byte)0, (byte)0, "server", "deadlock", string.Empty, 1, null]);
        var errors = typeof(SqlErrorCollection).GetConstructor(flags, binder: null, Type.EmptyTypes, modifiers: null)!.Invoke([]);
        typeof(SqlErrorCollection).GetMethod("Add", flags, [typeof(SqlError)])!.Invoke(errors, [error]);
        return (SqlException)typeof(SqlException)
            .GetMethod("CreateException", flags, [typeof(SqlErrorCollection), typeof(string), typeof(Guid), typeof(Exception)])!
            .Invoke(null, [errors, "16.0.0", Guid.NewGuid(), null])!;
    }
}
