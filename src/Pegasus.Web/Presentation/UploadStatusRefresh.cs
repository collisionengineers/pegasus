using Pegasus.Core.Intake;

namespace Pegasus.Web.Presentation;

/// <summary>
/// How long a bounded upload-status page waits before reloading itself — the
/// one owner of that cadence, read by both the single-file and the grouped
/// status page and carried to the shared <c>data-auto-refresh</c> script.
/// </summary>
/// <remarks>
/// Work whose next attempt is already scheduled cannot progress before its
/// recorded due time, so the page waits for it instead of reloading every two
/// seconds for the thirty minutes to two hours a late attempt can be away.
/// The wait is still bounded at the top: the due time is what the retry
/// schedule intends, not a promise, and a page that went quiet for two hours
/// would stop reflecting anything else that happened to the receipt.
/// </remarks>
public static class UploadStatusRefresh
{
    /// <summary>
    /// The fastest the page ever reloads, and what everything that could
    /// progress at any moment waits.
    /// </summary>
    public const int MinimumMilliseconds = 2_000;

    private const int MaximumMilliseconds = 60_000;

    public static int DelayMilliseconds(QueuedIntakeStatus? status, DateTimeOffset nowUtc) =>
        status?.RetryDueAtUtc is { } dueAtUtc
            ? Math.Clamp(
                (int)Math.Ceiling((dueAtUtc - nowUtc).TotalMilliseconds),
                MinimumMilliseconds,
                MaximumMilliseconds)
            : MinimumMilliseconds;
}

/// <summary>
/// What an upload status page's script asks between reloads: whether anything
/// is still moving, how long to wait before asking again, the current page
/// phase, processed/retrying counts, and each file's queue state and rendered
/// state label. The one answer both status pages return from their Status
/// handler.
/// </summary>
public sealed record UploadStatusAnswer(
    bool Moving,
    int? NextDelayMs,
    IReadOnlyList<UploadStatusAnswerMember> Members,
    string? Phase = null,
    int ProcessedCount = 0,
    int RetryingCount = 0)
{
    public static UploadStatusAnswer Of(
        int? nextDelayMs,
        IEnumerable<UploadStatusAnswerMember> members,
        string? phase = null)
    {
        var list = members.ToArray();
        var processed = list.Count(item => item.State is "complete" or "failed");
        var retrying = list.Count(item => item.Retrying);
        return new(nextDelayMs is not null, nextDelayMs, list, phase, processed, retrying);
    }
}

/// <summary>
/// One file's queue state, lower case, with the rendered state label and tone
/// produced by the hosting page's own file-state rule; a file with no status
/// row yet is received.
/// </summary>
public sealed record UploadStatusAnswerMember(
    Guid Id,
    string State,
    string? Label = null,
    string? Tone = null,
    bool Retrying = false)
{
    public static UploadStatusAnswerMember Of(
        Guid id,
        QueuedIntakeStatusKind? status,
        string? label = null,
        string? tone = null,
        bool retrying = false) =>
        new(id, (status ?? QueuedIntakeStatusKind.Received).ToString().ToLowerInvariant(), label, tone, retrying);
}
