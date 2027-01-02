using Pegasus.Core.Identity;
using Pegasus.Core.Notifications;

namespace Pegasus.Core.Operations;

/// <summary>
/// Where a person's rundown of one source stands: the time their last one
/// covered up to and when it was recorded, both null until one is recorded, the
/// latest time a window read now may end at, and, for a mailbox, when that
/// mailbox was last read and whether its last read failed.
/// </summary>
public sealed record StaffRundown(
    string Source,
    DateTimeOffset? CoveredToUtc,
    DateTimeOffset? RecordedAtUtc,
    DateTimeOffset WindowEndUtc,
    DateTimeOffset? MailboxLastReadAtUtc,
    bool MailboxReadFailed);

/// <summary>
/// The marker as it stands after a record, and whether that record moved it.
/// </summary>
public sealed record StaffRundownRecorded(
    string Source,
    DateTimeOffset CoveredToUtc,
    DateTimeOffset RecordedAtUtc,
    bool Moved);

/// <summary>One person's stored marker for one source.</summary>
public sealed record StaffRundownMarker(DateTimeOffset CoveredToUtc, DateTimeOffset RecordedAtUtc);

/// <summary>When one approved mailbox was last read, and whether its last read failed.</summary>
public sealed record StaffRundownMailboxRead(DateTimeOffset? LastReadAtUtc, bool Failed);

public interface IStaffRundownStore
{
    Task<StaffRundownMarker?> FindAsync(Guid staffId, string source, CancellationToken cancellationToken);

    /// <summary>The approved mailbox's own last read; null when it has never been read.</summary>
    Task<StaffRundownMailboxRead?> FindMailboxReadAsync(
        string mailboxAddress,
        CancellationToken cancellationToken);

    /// <summary>
    /// Applies <see cref="StaffRundownPolicy.Moves"/> to the stored marker and
    /// writes the new one in the same transaction, so of two records made at
    /// once the later time stands. Answers the marker as stored after the call.
    /// </summary>
    Task<StaffRundownRecorded> RecordAsync(
        Guid staffId,
        string source,
        DateTimeOffset fromUtc,
        DateTimeOffset coveredToUtc,
        DateTimeOffset recordedAtUtc,
        CancellationToken cancellationToken);
}

public static class StaffRundownPolicy
{
    /// <summary>The source that is WhatsApp; every other source is an approved mailbox's address.</summary>
    public const string WhatsAppSource = "whatsapp";

    /// <summary>The longest source: an approved mailbox's address.</summary>
    public const int SourceMaxLength = 320;

    /// <summary>
    /// How far before now a rundown's window ends. A message's
    /// <c>RetainedAtUtc</c> is stamped before its write commits, and a retried
    /// WhatsApp batch keeps its first stamp, so a message can become visible a
    /// little after its stamp. A window that ended at now could miss such a
    /// message for good: the next window would start after its stamp.
    /// </summary>
    public static readonly TimeSpan SettleMargin = TimeSpan.FromMinutes(5);

    public static DateTimeOffset WindowEnd(DateTimeOffset nowUtc) => nowUtc - SettleMargin;

    public static bool IsWhatsApp(string? source) =>
        string.Equals(source?.Trim(), WhatsAppSource, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether a rundown of <paramref name="fromUtc"/> to
    /// <paramref name="coveredToUtc"/> moves the stored time. The first one
    /// does. After that one that starts later than the stored time leaves it,
    /// because the time between was not covered and the next rundown must still
    /// start there; and the stored time only moves forward.
    /// </summary>
    public static bool Moves(
        DateTimeOffset? storedCoveredToUtc,
        DateTimeOffset fromUtc,
        DateTimeOffset coveredToUtc) =>
        storedCoveredToUtc is not { } stored
        || (fromUtc <= stored && coveredToUtc > stored);
}

/// <summary>
/// The time each member of staff's last rundown of a source covered up to: one
/// approved mailbox that Receives, or WhatsApp. It is the caller's own; nobody
/// reads or records another person's.
/// </summary>
public sealed class StaffRundowns(
    IStaffRundownStore store,
    IApprovedMailboxPolicy mailboxes,
    TimeProvider timeProvider)
{
    private readonly IStaffRundownStore store = store ?? throw new ArgumentNullException(nameof(store));

    private readonly IApprovedMailboxPolicy mailboxes =
        mailboxes ?? throw new ArgumentNullException(nameof(mailboxes));

    private readonly TimeProvider timeProvider =
        timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

    public async Task<StaffRundown> GetAsync(
        ActionActor actor,
        string source,
        CancellationToken cancellationToken = default)
    {
        var staffId = RequireStaff(actor);
        var normalized = await RequireSourceAsync(source, cancellationToken);
        var marker = await store.FindAsync(staffId, normalized, cancellationToken);
        var read = StaffRundownPolicy.IsWhatsApp(normalized)
            ? null
            : await store.FindMailboxReadAsync(normalized, cancellationToken);
        return new(
            normalized,
            marker?.CoveredToUtc,
            marker?.RecordedAtUtc,
            StaffRundownPolicy.WindowEnd(timeProvider.GetUtcNow()),
            read?.LastReadAtUtc,
            read?.Failed ?? false);
    }

    public async Task<StaffRundownRecorded> RecordAsync(
        ActionActor actor,
        string source,
        DateTimeOffset fromUtc,
        DateTimeOffset coveredToUtc,
        CancellationToken cancellationToken = default)
    {
        var staffId = RequireStaff(actor);
        var normalized = await RequireSourceAsync(source, cancellationToken);
        if (fromUtc > coveredToUtc)
        {
            throw new ArgumentException("fromUtc is later than coveredToUtc.", nameof(fromUtc));
        }

        var now = timeProvider.GetUtcNow();
        if (coveredToUtc > StaffRundownPolicy.WindowEnd(now))
        {
            throw new ArgumentException(
                "coveredToUtc is later than five minutes before now.",
                nameof(coveredToUtc));
        }

        return await store.RecordAsync(
            staffId,
            normalized,
            fromUtc.ToUniversalTime(),
            coveredToUtc.ToUniversalTime(),
            now,
            cancellationToken);
    }

    private static Guid RequireStaff(ActionActor actor)
    {
        StaffAuthorization.Require(actor, StaffAccessRight.AccessStaffApplication);
        return StaffNotificationPolicy.StaffId(actor)
            ?? throw new StaffAuthorizationException(StaffAccessRight.AccessStaffApplication);
    }

    private async Task<string> RequireSourceAsync(string source, CancellationToken cancellationToken)
    {
        if (StaffRundownPolicy.IsWhatsApp(source))
        {
            return StaffRundownPolicy.WhatsAppSource;
        }

        string address;
        try
        {
            address = ApprovedMailboxAddress.Normalize(source);
        }
        catch (ArgumentException)
        {
            throw new ArgumentException(
                "source is not whatsapp or a Receiving approved mailbox.",
                nameof(source));
        }

        return await mailboxes.IsApprovedAsync(address, ApprovedMailboxRouteScope.Incoming, cancellationToken)
            ? address
            : throw new ArgumentException(
                "source is not whatsapp or a Receiving approved mailbox.",
                nameof(source));
    }
}
