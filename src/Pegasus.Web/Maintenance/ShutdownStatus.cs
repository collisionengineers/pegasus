namespace Pegasus.Web.Maintenance;

internal static class ShutdownStatus
{
    public const string Path = "/maintenance/shutdown-status";

    public static async Task<IResult> ReadAsync(
        HttpContext http,
        ShutdownScheduleReader reader,
        CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (http.User.Identity?.IsAuthenticated != true)
        {
            return Results.Unauthorized();
        }

        var snapshot = await reader.ReadAsync(cancellationToken);
        return snapshot.Phase switch
        {
            ShutdownPhase.Countdown => Results.Ok(new
            {
                id = snapshot.ReleaseId,
                remainingMilliseconds = snapshot.RemainingMilliseconds,
                durationMilliseconds = snapshot.DurationMilliseconds,
                untilStartMilliseconds = snapshot.UntilStartMilliseconds,
                maintenance = false
            }),
            ShutdownPhase.Maintenance => Results.Ok(new
            {
                id = snapshot.ReleaseId,
                remainingMilliseconds = 0L,
                durationMilliseconds = snapshot.DurationMilliseconds,
                untilStartMilliseconds = snapshot.UntilStartMilliseconds,
                maintenance = true
            }),
            // Answer 200 (never 5xx: infra/modules/platform.bicep's web-http5xx
            // Sev1 alert fires on more than one 5xx in five minutes) so normal
            // tabs ignore a transient SQL failure and tabs already showing the
            // maintenance page keep polling instead of reloading early.
            ShutdownPhase.Unavailable => Results.Ok(new
            {
                unavailable = true
            }),
            _ => Results.NoContent()
        };
    }
}
