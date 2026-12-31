namespace Pegasus.Infrastructure.Custody;

/// <summary>
/// When a minute sweep of the Worker looks at everything it answers for, and
/// not only at what is recent. A look at everything reads each row it covers
/// to find that most need nothing, which a sweep cannot afford every minute;
/// the looks between read the last <see cref="RecentWindow"/> alone. The
/// process remembers it, so the first look after a start is a whole one.
/// </summary>
internal sealed class WholeLook
{
    /// <summary>How long a whole look stands once it has left nothing to do.</summary>
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    /// <summary>
    /// How far back a look between two whole looks goes: the interval, and
    /// five minutes for a run that starts late and for the clock of the
    /// process that stamped the row.
    /// </summary>
    internal static readonly TimeSpan RecentWindow = Interval + TimeSpan.FromMinutes(5);

    private readonly Lock gate = new();

    /// <summary>Until when the last whole look stands; null until one does.</summary>
    private DateTimeOffset? standsUntilUtc;

    /// <summary>Whether the look made now is a whole one.</summary>
    internal bool IsDue(DateTimeOffset now)
    {
        lock (gate)
        {
            return standsUntilUtc is not { } until || now >= until;
        }
    }

    /// <summary>
    /// The whole look made at <paramref name="now"/> stands for the interval.
    /// One that is not reported here leaves the next look a whole one.
    /// </summary>
    internal void Stand(DateTimeOffset now)
    {
        lock (gate)
        {
            standsUntilUtc = now + Interval;
        }
    }
}
