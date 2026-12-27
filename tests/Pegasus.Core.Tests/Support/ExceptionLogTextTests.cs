using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Support;

namespace Pegasus.Core.Tests.Support;

/// <summary>
/// Engineer-facing sweep failure text names the outer failure and, once, the
/// wrapped SQL error's number and message. Core cannot reference SqlClient, so
/// the helper reads the number property by reflection.
/// </summary>
public sealed class ExceptionLogTextTests
{
    private const string Outer = "An error occurred while saving the entity changes.";
    private const string Inner = "Cannot insert duplicate key row in object 'dbo.Cases'.";

    [Fact]
    public void DescribeKeepsAPlainExceptionAsItsTypeAndMessage()
    {
        Assert.Equal(
            "IOException: temporary database failure",
            ExceptionLogText.Describe(new IOException("temporary database failure")));
        Assert.Equal(
            "IOException",
            ExceptionLogText.TypeOrSql(new IOException("temporary database failure")));
        Assert.Equal(
            "temporary database failure",
            ExceptionLogText.MessageWithSql(new IOException("temporary database failure")));
    }

    [Fact]
    public void DescribeAddsTheInnerSqlErrorNumberAndMessageOnce()
    {
        var failure = new DbUpdateException(Outer, TestSqlException.Create(2627, Inner));

        var described = ExceptionLogText.Describe(failure);

        Assert.Equal($"DbUpdateException: {Outer} (SQL error 2627: {Inner})", described);
        Assert.Equal(1, Occurrences(described, Inner));
    }

    [Fact]
    public void TypeOrSqlAddsTheInnerSqlErrorToTheType()
    {
        var failure = new DbUpdateException(Outer, TestSqlException.Create(229, Inner));

        var described = ExceptionLogText.TypeOrSql(failure);

        Assert.Equal($"DbUpdateException: {Outer} (SQL error 229: {Inner})", described);
        Assert.Equal(1, Occurrences(described, Inner));
    }

    [Fact]
    public void MessageWithSqlAddsTheInnerSqlErrorToTheMessage()
    {
        var failure = new DbUpdateException(Outer, TestSqlException.Create(1205, Inner));

        var described = ExceptionLogText.MessageWithSql(failure);

        Assert.Equal($"{Outer} (SQL error 1205: {Inner})", described);
        Assert.Equal(1, Occurrences(described, Inner));
    }

    [Fact]
    public void AnOuterSqlExceptionNamesItsNumberWithoutRepeatingItsMessage()
    {
        var failure = TestSqlException.Create(2627, Inner);

        var described = ExceptionLogText.Describe(failure);

        Assert.Equal($"SqlException: {Inner} (SQL error 2627)", described);
        Assert.Equal(1, Occurrences(described, Inner));
    }

    private static int Occurrences(string value, string part)
    {
        var count = 0;
        for (var index = value.IndexOf(part, StringComparison.Ordinal);
            index >= 0;
            index = value.IndexOf(part, index + part.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

}
