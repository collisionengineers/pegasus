using Pegasus.Core.Operations;

namespace Pegasus.Core.WhatsApp;

/// <summary>
/// How long a message not linked to a Case is kept: whole days from 1 to 14,
/// 14 unless an Administrator changes it. Messages linked to a Case, messages
/// an Image Intake item was made from and the files filed from them are kept
/// for good.
/// </summary>
public static class WhatsAppRetention
{
    public const int MinimumDays = 1;
    public const int MaximumDays = 14;
    public const int DefaultDays = 14;

    public static bool Accepts(int? days) => days >= MinimumDays && days <= MaximumDays;
}

/// <summary>
/// Stable identifiers for configured WhatsApp readers: lowercase ASCII slugs
/// of up to 32 characters, matching the <c>WhatsAppBridgeStates.Id</c> key and
/// observation rows.
/// </summary>
public static class WhatsAppReaderIds
{
    public const string Default = "default";
    public const int MaximumLength = 32;

    public static bool IsValid(string? readerId)
    {
        if (string.IsNullOrWhiteSpace(readerId))
        {
            return false;
        }

        var trimmed = readerId.Trim().ToLowerInvariant();
        if (trimmed.Length is 0 or > MaximumLength)
        {
            return false;
        }

        if (!IsAsciiLowerOrDigit(trimmed[0]))
        {
            return false;
        }

        for (var index = 1; index < trimmed.Length; index++)
        {
            var c = trimmed[index];
            if (!IsAsciiLowerOrDigit(c) && c is not ('_' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Returns the canonical lowercase reader id, or throws when it is blank, too long or invalid.</summary>
    public static string Normalize(string? readerId)
    {
        if (!IsValid(readerId))
        {
            throw new ArgumentException(
                "A WhatsApp reader id must be 1 to 32 lowercase ASCII letters, digits, hyphens or underscores, starting with a letter or digit.",
                nameof(readerId));
        }

        return readerId!.Trim().ToLowerInvariant();
    }

    private static bool IsAsciiLowerOrDigit(char c) =>
        char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c);
}

/// <summary>The WhatsApp readers configured on this deployment, ordered by reader id.</summary>
public sealed class WhatsAppReaderDirectory
{
    public static WhatsAppReaderDirectory Empty { get; } = new([]);

    public WhatsAppReaderDirectory(IEnumerable<string> readerIds)
    {
        ArgumentNullException.ThrowIfNull(readerIds);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var normalized = new List<string>();
        foreach (var raw in readerIds)
        {
            var id = WhatsAppReaderIds.Normalize(raw);
            if (!seen.Add(id))
            {
                throw new ArgumentException($"Duplicate WhatsApp reader id '{id}'.", nameof(readerIds));
            }

            normalized.Add(id);
        }

        normalized.Sort(StringComparer.Ordinal);
        ReaderIds = normalized;
    }

    public IReadOnlyList<string> ReaderIds { get; }

    public bool IsConfigured => ReaderIds.Count > 0;
}

/// <summary>
/// What the reader on an office PC says about itself with every batch and
/// every heartbeat: whether WhatsApp is open, how many keys it could load and
/// how many records it could not decrypt or decode.
/// </summary>
public sealed record WhatsAppBridgeHealthReport(
    string? HostMachineName,
    bool WhatsAppProcessRunning,
    long? ManifestFileNumber,
    int LoadedKeyCount,
    int DecryptionFailureCount,
    int ProtobufFailureCount,
    int UndecodedRecordCount,
    string? UnresolvedKeyIdsJson,
    bool StoreResetDetected,
    DateTimeOffset? LastWalWriteUtc,
    long? DiskFreeBytes);

/// <summary>One reader's last report, as Pegasus recorded it.</summary>
public sealed record WhatsAppBridgeState(
    string ReaderId,
    WhatsAppBridgeHealthReport Report,
    DateTimeOffset? LastHeartbeatUtc,
    DateTimeOffset? LastSuccessfulBatchUtc,
    string? LastFailureCode)
{
    public DateTimeOffset? LastStoreChangeUtc { get; init; }
}

/// <summary>Why a reader stands in its current health state.</summary>
public enum WhatsAppBridgeHealthReason
{
    None,
    NeverReported,
    DecryptFailures,
    UndecodedRecords,
    HeartbeatSilent,
    DesktopClosed,
    StoreUnchanged
}

/// <summary>
/// The assessed health of one reader: its Service health state, the specific
/// reason, any fault code (<see cref="FailureCode"/>), the reason code shown on
/// Service health (<see cref="ReasonCode"/>), and the latest store-change time
/// across <c>LastWalWriteUtc</c> and <c>LastStoreChangeUtc</c>.
/// </summary>
public sealed record WhatsAppBridgeHealthAssessment(
    ServiceHealthState State,
    WhatsAppBridgeHealthReason Reason,
    string? FailureCode,
    string? ReasonCode,
    DateTimeOffset? LastStoreActivityUtc);

/// <summary>One configured or recorded reader paired with its assessed health.</summary>
public sealed record WhatsAppReaderHealthEntry(
    string ReaderId,
    string Label,
    WhatsAppBridgeState? State,
    WhatsAppBridgeHealthAssessment Assessment);

/// <summary>
/// The rows Pegasus keeps about configured WhatsApp readers. Each heartbeat or
/// accepted batch updates its own reader's row; Service health, Integrations,
/// the WhatsApp page and MCP read them.
/// </summary>
public interface IWhatsAppBridgeStates
{
    /// <summary>Every recorded reader row, ordered by reader id.</summary>
    Task<IReadOnlyList<WhatsAppBridgeState>> ListAsync(CancellationToken cancellationToken);

    /// <summary>The recorded state for one reader, or null when that reader has never reported.</summary>
    Task<WhatsAppBridgeState?> GetAsync(string readerId, CancellationToken cancellationToken);

    /// <summary>
    /// Records a report for <paramref name="readerId"/> received at <paramref name="nowUtc"/>;
    /// a batch the reader sent and Pegasus accepted also moves that reader's last-batch time.
    /// </summary>
    Task RecordAsync(
        string readerId,
        WhatsAppBridgeHealthReport report,
        bool batchAccepted,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);
}

/// <summary>
/// The one owner of how a reader's report becomes a health state. The rows are
/// evidence for Service health and staff views and nothing else: they raise no
/// alert and start no work.
/// </summary>
public static class WhatsAppBridgeHealthPolicy
{
    /// <summary>A reader is current while it has reported within this long.</summary>
    public static readonly TimeSpan CurrentWithin = TimeSpan.FromMinutes(5);

    public const string DecryptFailureCode = "decrypt_failures";
    public const string UndecodedRecordsCode = "undecoded_records";
    public const string DesktopClosedCode = "whatsapp_desktop_closed";
    public const string ConnectionStaleCode = "whatsapp_connection_stale";
    public const string StoreUnchangedCode = "whatsapp_store_unchanged";
    public static readonly TimeSpan StoreStaleAfter = TimeSpan.FromHours(2);

    /// <summary>Configured reader id plus last reported host machine name when distinct.</summary>
    public static string ReaderLabel(string readerId, string? hostMachineName)
    {
        var host = hostMachineName?.Trim();
        return !string.IsNullOrEmpty(host) && !string.Equals(host, readerId, StringComparison.OrdinalIgnoreCase)
            ? $"{readerId} ({host})"
            : readerId;
    }

    /// <summary>
    /// The latest evidence that the reader's WhatsApp store changed: the newer
    /// of <c>LastWalWriteUtc</c> and <c>LastStoreChangeUtc</c>. A replayed
    /// accepted batch is not evidence of a store change.
    /// </summary>
    public static DateTimeOffset? LastStoreActivityUtc(WhatsAppBridgeState? state)
    {
        if (state is null)
        {
            return null;
        }

        return (state.Report.LastWalWriteUtc, state.LastStoreChangeUtc) switch
        {
            ({ } wal, { } change) => wal >= change ? wal : change,
            ({ } wal, null) => wal,
            (null, { } change) => change,
            _ => null
        };
    }

    /// <summary>
    /// The failure the report carries, or null: records the reader could not
    /// decrypt (or has no key for), then records it could not decode.
    /// </summary>
    public static string? FailureCode(WhatsAppBridgeHealthReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (report.DecryptionFailureCount > 0 || HasUnresolvedKeys(report.UnresolvedKeyIdsJson))
        {
            return DecryptFailureCode;
        }

        return report.ProtobufFailureCount > 0 || report.UndecodedRecordCount > 0
            ? UndecodedRecordsCode
            : null;
    }

    /// <summary>True when the list of key ids has at least one; null, blank and an empty list have none.</summary>
    private static bool HasUnresolvedKeys(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            return document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array
                || document.RootElement.GetArrayLength() > 0;
        }
        catch (System.Text.Json.JsonException)
        {
            return true;
        }
    }

    /// <summary>
    /// Assesses one reader: configured until it has reported; failed on
    /// decryption or undecoded faults; partial when silent over five minutes,
    /// when WhatsApp Desktop is closed, or when its store has not changed
    /// within the working-time threshold; current
    /// otherwise.
    /// </summary>
    public static WhatsAppBridgeHealthAssessment Assess(
        WhatsAppBridgeState? state,
        DateTimeOffset nowUtc,
        TimeSpan? storeStaleAfter = null)
    {
        var lastStore = LastStoreActivityUtc(state);
        if (state?.LastHeartbeatUtc is not { } heartbeat)
        {
            return new(ServiceHealthState.Configured, WhatsAppBridgeHealthReason.NeverReported, null, null, lastStore);
        }

        if (FailureCode(state.Report) is { } fault)
        {
            var reason = string.Equals(fault, DecryptFailureCode, StringComparison.Ordinal)
                ? WhatsAppBridgeHealthReason.DecryptFailures
                : WhatsAppBridgeHealthReason.UndecodedRecords;
            return new(ServiceHealthState.Failed, reason, fault, fault, lastStore);
        }

        if (nowUtc - heartbeat > CurrentWithin)
        {
            return new(ServiceHealthState.Partial, WhatsAppBridgeHealthReason.HeartbeatSilent, null, ConnectionStaleCode, lastStore);
        }

        if (!state.Report.WhatsAppProcessRunning)
        {
            return new(ServiceHealthState.Partial, WhatsAppBridgeHealthReason.DesktopClosed, null, DesktopClosedCode, lastStore);
        }

        if (lastStore is { } changed && WorkingTimeExceeds(changed, nowUtc, storeStaleAfter ?? StoreStaleAfter))
        {
            return new(ServiceHealthState.Partial, WhatsAppBridgeHealthReason.StoreUnchanged, null, StoreUnchangedCode, lastStore);
        }

        return new(ServiceHealthState.Current, WhatsAppBridgeHealthReason.None, null, null, lastStore);
    }

    private static bool WorkingTimeExceeds(DateTimeOffset fromUtc, DateTimeOffset untilUtc, TimeSpan limit)
    {
        if (fromUtc >= untilUtc)
        {
            return false;
        }

        var day = LondonCalendar.DateAt(fromUtc);
        var lastDay = LondonCalendar.DateAt(untilUtc);
        var elapsed = TimeSpan.Zero;
        while (day <= lastDay)
        {
            if (day.DayOfWeek is not DayOfWeek.Saturday and not DayOfWeek.Sunday)
            {
                var start = LondonCalendar.ToUtc(day.ToDateTime(new TimeOnly(8, 30)));
                var end = LondonCalendar.ToUtc(day.ToDateTime(new TimeOnly(17, 30)));
                var overlapStart = start > fromUtc ? start : fromUtc;
                var overlapEnd = end < untilUtc ? end : untilUtc;
                if (overlapEnd > overlapStart)
                {
                    elapsed += overlapEnd - overlapStart;
                    if (elapsed > limit)
                    {
                        return true;
                    }
                }
            }

            if (day == lastDay)
            {
                break;
            }
            day = day.AddDays(1);
        }
        return false;
    }

    /// <summary>
    /// Failed when the reader reports faults; partial when it has not reported
    /// for five minutes or WhatsApp is closed on the office PC; current
    /// otherwise; no recorded activity when it has never reported.
    /// </summary>
    public static ServiceHealthState State(WhatsAppBridgeState? state, DateTimeOffset nowUtc) =>
        Assess(state, nowUtc).State;

    /// <summary>
    /// Pairs every configured reader (including those that have never reported)
    /// with its latest recorded state and assessment. When no configured list
    /// is supplied, reflects recorded rows directly or a single unconfigured row.
    /// </summary>
    public static IReadOnlyList<WhatsAppReaderHealthEntry> ResolveReaders(
        IReadOnlyList<string> configuredReaderIds,
        IReadOnlyList<WhatsAppBridgeState> recorded,
        DateTimeOffset nowUtc,
        TimeSpan? storeStaleAfter = null)
    {
        ArgumentNullException.ThrowIfNull(configuredReaderIds);
        ArgumentNullException.ThrowIfNull(recorded);

        var byId = new Dictionary<string, WhatsAppBridgeState>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in recorded)
        {
            byId[row.ReaderId] = row;
        }

        if (configuredReaderIds.Count > 0)
        {
            var entries = new List<WhatsAppReaderHealthEntry>(configuredReaderIds.Count);
            foreach (var readerId in configuredReaderIds)
            {
                byId.TryGetValue(readerId, out var state);
                entries.Add(new(
                    readerId,
                    ReaderLabel(readerId, state?.Report.HostMachineName),
                    state,
                    Assess(state, nowUtc, storeStaleAfter)));
            }

            return entries;
        }

        if (recorded.Count == 0)
        {
            return
            [
                new(
                    WhatsAppReaderIds.Default,
                    WhatsAppReaderIds.Default,
                    null,
                    Assess(null, nowUtc, storeStaleAfter))
            ];
        }

        return
        [
            .. recorded
                .OrderBy(item => item.ReaderId, StringComparer.Ordinal)
                .Select(state => new WhatsAppReaderHealthEntry(
                    state.ReaderId,
                    ReaderLabel(state.ReaderId, state.Report.HostMachineName),
                    state,
                    Assess(state, nowUtc, storeStaleAfter)))
        ];
    }

    /// <summary>
    /// Selects the representative reader state for staff surfaces (<c>/WhatsApp</c>
    /// and Case <c>Files › WhatsApp</c>): any current reader keeps the surface
    /// current; a warning shows only when no configured reader is current.
    /// </summary>
    public static WhatsAppReaderHealthEntry? SelectPrimaryForStaff(
        IReadOnlyList<WhatsAppReaderHealthEntry> readers)
    {
        ArgumentNullException.ThrowIfNull(readers);
        if (readers.Count == 0)
        {
            return null;
        }

        return LatestInState(readers, ServiceHealthState.Current)
            ?? LatestInState(readers, ServiceHealthState.Failed)
            ?? LatestInState(readers, ServiceHealthState.Partial)
            ?? readers[0];
    }

    private static WhatsAppReaderHealthEntry? LatestInState(
        IReadOnlyList<WhatsAppReaderHealthEntry> readers,
        ServiceHealthState state)
    {
        WhatsAppReaderHealthEntry? best = null;
        foreach (var entry in readers)
        {
            if (entry.Assessment.State != state)
            {
                continue;
            }

            if (best is null
                || (entry.State?.LastHeartbeatUtc ?? DateTimeOffset.MinValue)
                    > (best.State?.LastHeartbeatUtc ?? DateTimeOffset.MinValue))
            {
                best = entry;
            }
        }

        return best;
    }
}
