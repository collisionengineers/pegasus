namespace Pegasus.Core.Operations;

/// <summary>
/// Microsoft refused a preparation request with 429 (draft, attachment or
/// upload session): it was not carried out, so the same request may be made
/// again. <see cref="RetryAfter"/> is the wait Microsoft asked for, or null
/// when it asked for none.
/// </summary>
public sealed class StaffMailThrottledException(TimeSpan? retryAfter)
    : Exception("Microsoft Graph throttled a staff mail preparation request.")
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>
/// Asks whether a preparation step that has just failed may be tried again.
/// <paramref name="attemptsMade"/> is how many times the step has been tried
/// and <paramref name="retryAfter"/> the wait Microsoft asked for, if any.
/// The answer waits out the delay and rechecks the send before it says yes,
/// so a no means the step stops with the fault it had.
/// </summary>
public delegate Task<bool> StaffMailMayRetry(
    int attemptsMade, TimeSpan? retryAfter, CancellationToken cancellationToken);

/// <summary>
/// Records the fault that stopped a staff send before it left, once, with the
/// operation's stage: the operation itself keeps only a failure code.
/// </summary>
public delegate void StaffMailPreSendFaultLog(
    StaffMailOperation operation, string failureCode, Exception fault);

/// <summary>
/// How many times, and after what wait, one staff mail preparation step (the
/// draft, an attachment, an upload session) is tried again (operator,
/// 16 December 2026: "Each preparation step is tried up to three times,
/// waiting a quarter then half a second, or the wait Microsoft asks for up to
/// 10 seconds. After that it stops."). The send itself is never repeated.
/// </summary>
public static class StaffMailPreparationRetry
{
    public const int MaximumAttempts = 3;

    public static readonly TimeSpan MaximumRetryAfter = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The wait before the next attempt, or null when there is none: the
    /// attempts are spent, or Microsoft asked for longer than
    /// <see cref="MaximumRetryAfter"/>.
    /// </summary>
    public static TimeSpan? DelayAfter(int attemptsMade, TimeSpan? retryAfter)
    {
        if (attemptsMade < 1 || attemptsMade >= MaximumAttempts)
        {
            return null;
        }
        if (retryAfter is { } asked && asked > TimeSpan.Zero)
        {
            return asked > MaximumRetryAfter ? null : asked;
        }
        return TimeSpan.FromMilliseconds(250 * attemptsMade);
    }
}
