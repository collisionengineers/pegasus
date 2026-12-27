using System.Globalization;
using System.Reflection;

namespace Pegasus.Core.Support;

/// <summary>
/// Engineer-facing failure text for the Worker's sweep logs. Core cannot
/// reference Microsoft.Data.SqlClient, so an inner SQL exception's number is
/// read from its public <c>Number</c> property; its message is the exception's
/// own <see cref="Exception.Message"/>.
/// </summary>
public static class ExceptionLogText
{
    /// <summary>
    /// "{type}: {message}", followed by the inner SQL error's number and
    /// message when the exception chain wraps one. The SQL message is written
    /// once: when the SQL exception is the outer exception only its number is
    /// added.
    /// </summary>
    public static string Describe(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var text = $"{exception.GetType().Name}: {exception.Message}";
        return SqlError(exception) is { } sql
            ? $"{text} ({SqlSuffix(exception, sql)})"
            : text;
    }

    /// <summary>
    /// The exception's type name, or its type, message and inner SQL error
    /// when it wraps one. Used where a sweep logged only the type before.
    /// </summary>
    public static string TypeOrSql(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return SqlError(exception) is { } sql
            ? $"{exception.GetType().Name}: {exception.Message} ({SqlSuffix(exception, sql)})"
            : exception.GetType().Name;
    }

    /// <summary>
    /// The exception's message, followed by the inner SQL error's number and
    /// message when it wraps one. Used beside a log field that already carries
    /// the exception's type.
    /// </summary>
    public static string MessageWithSql(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return SqlError(exception) is { } sql
            ? $"{exception.Message} ({SqlSuffix(exception, sql)})"
            : exception.Message;
    }

    /// <summary>
    /// The SQL error number when the exception or one it wraps is a
    /// <c>SqlException</c>; otherwise null.
    /// </summary>
    public static int? SqlErrorNumber(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return SqlError(exception)?.Number;
    }

    private static (int Number, string Message)? SqlError(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            var type = current.GetType();
            if (type.FullName != "Microsoft.Data.SqlClient.SqlException")
            {
                continue;
            }

            if (type.GetProperty("Number", BindingFlags.Public | BindingFlags.Instance)?.GetValue(current) is int number)
            {
                return (number, current.Message);
            }
        }

        return null;
    }

    private static string SqlSuffix(Exception exception, (int Number, string Message) sql) =>
        string.Equals(sql.Message, exception.Message, StringComparison.Ordinal)
            ? $"SQL error {sql.Number.ToString(CultureInfo.InvariantCulture)}"
            : string.Create(
                CultureInfo.InvariantCulture,
                $"SQL error {sql.Number}: {sql.Message}");
}
