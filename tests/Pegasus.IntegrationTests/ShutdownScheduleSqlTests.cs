using Microsoft.Data.SqlClient;

namespace Pegasus.IntegrationTests;

[Trait("Category", "SqlServer")]
public sealed class ShutdownScheduleSqlTests
{
    [Fact]
    public async Task ConcurrentAcquisitionHasOneOwnerAndOnlyThatOwnerCanClear()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "AGENTS.md"))) { root = root.Parent; }
        Assert.NotNull(root);
        var source = (await File.ReadAllTextAsync(Path.Combine(root.FullName, "scripts", "Invoke-Release.ps1")))
            .Replace("\r\n", "\n", StringComparison.Ordinal);
        var start = source.IndexOf("    $query = @\"\n", StringComparison.Ordinal);
        Assert.True(start >= 0);
        start += "    $query = @\"\n".Length;
        var end = source.IndexOf("\n\"@", start, StringComparison.Ordinal);
        Assert.True(end > start);
        var acquisition = source[start..end];
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = 0;
        async Task<bool> Acquire(Guid id)
        {
            await using var connection = database.CreateConnection();
            await connection.OpenAsync();
            if (Interlocked.Increment(ref ready) == 2) { gate.SetResult(); }
            await gate.Task;
            await using var command = connection.CreateCommand();
            command.CommandText = acquisition.Replace("$ReleaseId", id.ToString(), StringComparison.Ordinal)
                .Replace("$CountdownMinutes", "1", StringComparison.Ordinal);
            try { await command.ExecuteNonQueryAsync(); return true; }
            catch (SqlException exception) when (exception.Number == 51000) { return false; }
        }
        var a = Acquire(first);
        var b = Acquire(second);
        var results = await Task.WhenAll(a, b);
        Assert.NotEqual(results[0], results[1]);
        var winner = results[0] ? first : second;
        var loser = results[0] ? second : first;
        await using var check = database.CreateConnection();
        await check.OpenAsync();
        await using var clear = check.CreateCommand();
        clear.CommandText = "DELETE FROM dbo.ShutdownSchedule WHERE Slot = 1 AND ReleaseId = @id";
        clear.Parameters.AddWithValue("@id", loser);
        Assert.Equal(0, await clear.ExecuteNonQueryAsync());
        clear.Parameters[0].Value = winner;
        Assert.Equal(1, await clear.ExecuteNonQueryAsync());
    }
}
