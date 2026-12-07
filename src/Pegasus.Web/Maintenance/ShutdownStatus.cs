using Microsoft.EntityFrameworkCore;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.Web.Maintenance;

internal static class ShutdownStatus
{
    public const string Path = "/maintenance/shutdown-status";

    public static async Task<IResult> ReadAsync(HttpContext http, IDbContextFactory<PegasusDbContext> factory, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (http.User.Identity?.IsAuthenticated != true)
        {
            return Results.Unauthorized();
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var connection = db.Database.GetDbConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DECLARE @now datetime2 = SYSUTCDATETIME();
            SELECT ReleaseId, DATEDIFF_BIG(millisecond, @now, EndsAt),
                   DATEDIFF_BIG(millisecond, StartsAt, EndsAt),
                   DATEDIFF_BIG(millisecond, @now, StartsAt)
            FROM dbo.ShutdownSchedule
            WHERE Slot = 1 AND DATEDIFF_BIG(millisecond, @now, EndsAt) > 0
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return Results.NoContent();
        }

        return Results.Ok(new { id = reader.GetGuid(0), remainingMilliseconds = reader.GetInt64(1), durationMilliseconds = reader.GetInt64(2), untilStartMilliseconds = reader.GetInt64(3) });
    }
}
