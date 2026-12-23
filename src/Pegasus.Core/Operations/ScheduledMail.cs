using System.Globalization;
using System.Text.Json.Serialization;
using Pegasus.Core.Identity;
using Pegasus.Core.Reports;

namespace Pegasus.Core.Operations;

public enum ScheduledMailState { Pending, Dispatching, Review, Cancelled, Accepted, Unknown }

public sealed record ScheduledMail(
    Guid Id, Guid CaseId, long CaseVersion, DateTimeOffset DueUtc, long Version,
    ScheduledMailState State, StaffMailSendCommand Mail,
    ReportSendReadinessRequest? Report = null, ReportSendReadinessRequest? Second = null,
    bool IsInitial = false)
{
    public string? FromAddress { get; init; }
    public string? ReasonCode { get; init; }
    public bool Unreadable { get; init; }
    public bool CanReschedule { get; init; }
    [JsonIgnore]
    public bool AwaitingSent { get; init; }
    [JsonIgnore]
    public bool CanCheckSent { get; init; }
    [JsonIgnore]
    public string? BookingEvidenceJson { get; init; }
    [JsonIgnore]
    public IReadOnlyList<string> HoldReasons { get; init; } = [];
    public static TimeSpan Window => TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long before a booked minute a Worker run takes the booking and
    /// waits for the minute to start. The every-minute timer can fire a few
    /// milliseconds before the minute; without this the booking would wait
    /// for the next run, which falls a whole minute after it was due.
    /// </summary>
    public static TimeSpan EarlyRun => TimeSpan.FromSeconds(5);
}

public interface IScheduledMailStore
{
    Task BookAsync(ScheduledMail item, CancellationToken cancellationToken);
    Task<IReadOnlyList<ScheduledMail>> ListAsync(Guid caseId, CancellationToken cancellationToken);
    Task<IReadOnlyList<ScheduledMail>> ListOpenReportsAsync(IReadOnlyCollection<Guid> caseIds, CancellationToken cancellationToken);
    Task<ScheduledMailWorkPage> ListWorkAsync(string? search, int page, CancellationToken cancellationToken);
    Task<bool> RequestCheckAsync(Guid caseId, Guid id, long version, DateTimeOffset nowUtc, CancellationToken cancellationToken);
    Task<bool> ChangeAsync(Guid caseId, Guid id, long version, DateTimeOffset? dueUtc, CancellationToken cancellationToken);
    Task<IReadOnlyList<ScheduledMail>> DueAsync(DateTimeOffset now, ScheduledMailCursor? after, CancellationToken cancellationToken);
    Task<bool> ClaimAsync(ScheduledMail item, CancellationToken cancellationToken);
    Task<IReadOnlyList<string>> HoldReasonsAsync(ScheduledMail item, CancellationToken cancellationToken);
    Task FinishAsync(Guid id, long claimedVersion, ScheduledMailState state, string? reasonCode,
        IReadOnlyList<string> holdReasons, CancellationToken cancellationToken);
    Task RecoverExpiredAsync(DateTimeOffset now, CancellationToken cancellationToken);
}

public sealed record ScheduledMailCursor(DateTimeOffset DueUtc, Guid Id);

public sealed record ScheduledMailWorkRow(Guid CaseId, string CaseReference, string Subject, string Owner,
    DateTimeOffset DueUtc, ScheduledMailState State, IReadOnlyList<string> Reasons);
public sealed record ScheduledMailWorkPage(IReadOnlyList<ScheduledMailWorkRow> Items, int TotalCount, int FilteredCount, int Page)
{
    public const int Size = 25;
    public int PageCount => Math.Max(1, (FilteredCount + Size - 1) / Size);
}

public static class ScheduledMailReasons
{
    public const string TimePassed = "time_passed";
    public const string Unreadable = "unreadable";
    public const string NotSent = "not_sent";
    public const string Refused = "refused";
    public const string Closed = "closed";
    public const string Held = "held";
    public const string Changed = "changed";
    public const string Recipients = "recipients";
    public const string Rules = "rules";
    public const string Report = "report";
    public const string Attachments = "attachments";
    public const string Staff = "staff";
    public const string Mailbox = "mailbox";
    public const string Original = "original";
    public const string OutcomeUnknown = "outcome_unknown";
}

/// <summary>
/// One recorded step of a Case's version: the version before and after it,
/// the kind of actor that took it (null when it cannot be read) and its
/// operation key.
/// </summary>
public sealed record CaseVersionStep(long BeforeVersion, long AfterVersion, ActorKind? Actor, string? OperationKey = null);

/// <summary>
/// Whether a Case's changes since a booking hold it as "The Case has
/// changed.". Only a change made by a person holds it so (operator,
/// 17 December 2026): a member of staff, in Pegasus, from Pegasus Desktop or
/// through their connector. Anything else, such as a Worker, an automatic
/// fill recorded as Automation or a Principal API submission, holds a
/// booking only through the specific checks. So do the steps the Sent poll
/// writes by itself in a sender's name, the after-send tasks of a link it
/// makes and a query an observed reply resolves, known by their operation
/// keys. The specific checks are: the report is no longer ready,
/// an attachment changed, the recipients or the Principal's rules changed,
/// or the Case was closed or put on hold. A version step whose actor cannot
/// be read, or that no recorded step explains, is treated as a person's, so
/// an unrecorded change still holds.
/// </summary>
public static class ScheduledMailChanges
{
    private static bool IsPerson(CaseVersionStep step) =>
        step.Actor is null || (step.Actor == ActorKind.Staff && !IsSentPollWork(step.OperationKey));

    private static bool IsSentPollWork(string? operationKey) =>
        operationKey is not null
        && (operationKey.StartsWith(Workflow.PollSentEvidence.AutoLinkOperationKeyPrefix, StringComparison.Ordinal)
            || operationKey.StartsWith(Lifecycle.CaseQueryRules.ObservedReplyOperationKeyPrefix, StringComparison.Ordinal));

    public static bool HoldsBooking(long bookedVersion, long currentVersion, IEnumerable<CaseVersionStep> steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        if (currentVersion == bookedVersion) return false;
        if (currentVersion < bookedVersion) return true;
        var since = steps.Where(step => step.AfterVersion > step.BeforeVersion
            && step.AfterVersion > bookedVersion && step.BeforeVersion < currentVersion).ToList();
        if (since.Any(IsPerson)) return true;
        // Every version from the booking to now must be one of those steps.
        var explained = bookedVersion;
        foreach (var step in since.OrderBy(step => step.BeforeVersion))
        {
            if (step.BeforeVersion > explained) return true;
            explained = Math.Max(explained, step.AfterVersion);
        }
        return explained < currentVersion;
    }
}

public static class ScheduledMailRecovery
{
    public static bool ProvedPreSend(StaffMailAttemptStage? stage, string? draftId, DateTimeOffset? submittedAtUtc) =>
        submittedAtUtc is null && (stage is StaffMailAttemptStage.CreateDraft or StaffMailAttemptStage.Attach
            || (stage is null && draftId is null));
}

public sealed class ScheduleMail(IScheduledMailStore store, TimeProvider clock)
{
    public static DateTimeOffset FutureMinute(string? value, DateTimeOffset now)
    {
        if (!DateTime.TryParseExact(value, "yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var local))
            throw new ArgumentException("Choose a future time.");
        var due = LondonCalendar.ToUtc(local);
        if (due <= now || LondonCalendar.TimeAt(due) != local)
        {
            throw new ArgumentException("Choose a future time.");
        }
        return due;
    }

    public Task BookAsync(StaffMailSendCommand mail, string? time, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(mail);
        if (mail.Purpose != StaffMailPurpose.GeneralCorrespondence)
            throw new ArgumentException("Only general correspondence can be scheduled here.", nameof(mail));
        return BookAsync(new ScheduledMail(Guid.NewGuid(), mail.ContextId, mail.ExpectedContextVersion,
            FutureMinute(time, clock.GetUtcNow()), 1, ScheduledMailState.Pending, mail), cancellationToken);
    }

    public Task BookReportAsync(PreparedReportMail report, long caseVersion, string? time, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(report);
        var command = report.Command;
        return BookAsync(new ScheduledMail(Guid.NewGuid(), command.Report.CaseId, caseVersion,
            FutureMinute(time, clock.GetUtcNow()), 1, ScheduledMailState.Pending, command.Mail,
            command.Report, command.SecondReport, report.IsInitial), cancellationToken);
    }

    private Task BookAsync(ScheduledMail item, CancellationToken cancellationToken)
    {
        RequireStaff(item.Mail.Actor);
        StaffMailSend.Validate(item.Mail);
        return store.BookAsync(item, cancellationToken);
    }

    public async Task<IReadOnlyList<ScheduledMail>> ListAsync(ActionActor actor, Guid caseId, CancellationToken cancellationToken)
    {
        RequireStaff(actor);
        return PresentOpenBookings(await store.ListAsync(caseId, cancellationToken));
    }

    public async Task<IReadOnlyList<ScheduledMail>> ListOpenReportsAsync(
        ActionActor actor, IReadOnlyCollection<Guid> caseIds, CancellationToken cancellationToken)
    {
        RequireStaff(actor);
        return PresentOpenBookings(await store.ListOpenReportsAsync(caseIds, cancellationToken));
    }

    private IReadOnlyList<ScheduledMail> PresentOpenBookings(IReadOnlyList<ScheduledMail> items)
    {
        var now = clock.GetUtcNow();
        return [.. items.Select(item => item.State == ScheduledMailState.Dispatching && !item.AwaitingSent
            && now - item.DueUtc >= ScheduledMail.Window
                ? item with { State = ScheduledMailState.Unknown }
                : item)];
    }

    public Task<ScheduledMailWorkPage> ListWorkAsync(ActionActor actor, string? search, int page, CancellationToken cancellationToken)
    {
        RequireStaff(actor);
        return store.ListWorkAsync(string.IsNullOrWhiteSpace(search) ? null : search.Trim(), Math.Max(1, page), cancellationToken);
    }

    public Task<bool> RequestCheckAsync(ActionActor actor, Guid caseId, Guid id, long version, CancellationToken cancellationToken)
    {
        RequireStaff(actor);
        return store.RequestCheckAsync(caseId, id, version, clock.GetUtcNow(), cancellationToken);
    }

    public Task<bool> ChangeAsync(ActionActor actor, Guid caseId, Guid id, long version,
        bool cancel, string? time, CancellationToken cancellationToken)
    {
        RequireStaff(actor);
        return store.ChangeAsync(caseId, id, version, cancel ? null : FutureMinute(time, clock.GetUtcNow()), cancellationToken);
    }

    private static void RequireStaff(ActionActor actor)
    {
        StaffAuthorization.Require(actor, StaffAccessRight.AccessStaffApplication);
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        if (actor.ViaConnector)
            throw new StaffAuthorizationException(StaffAccessRight.PerformCasework);
    }
}

public sealed class DispatchScheduledMail(
    IScheduledMailStore store, IStaffMailSend mail, SendCaseReport reports, TimeProvider clock)
{
    public async Task ExecuteAsync(CancellationToken cancellationToken)
        => await ExecuteAsync(ExecuteItemAsync, cancellationToken);

    public async Task ExecuteAsync(Func<ScheduledMail, CancellationToken, Task> dispatch, CancellationToken cancellationToken)
    {
        ScheduledMailCursor? cursor = null;
        var now = clock.GetUtcNow();
        await store.RecoverExpiredAsync(now, cancellationToken);
        var cutoff = now + ScheduledMail.EarlyRun;
        while (true)
        {
            var due = await store.DueAsync(cutoff, cursor, cancellationToken);
            if (due.Count == 0) break;
            foreach (var batch in due.Chunk(8))
                await Task.WhenAll(batch.Select(item => RunIsolatedAsync(item, dispatch, cancellationToken)));
            var last = due[^1];
            cursor = new(last.DueUtc, last.Id);
        }
    }

    private static async Task RunIsolatedAsync(ScheduledMail item, Func<ScheduledMail, CancellationToken, Task> dispatch,
        CancellationToken cancellationToken)
    {
        try { await dispatch(item, cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { /* Another due booking must still get its turn. */ }
    }

    public async Task ExecuteItemAsync(ScheduledMail item, CancellationToken cancellationToken)
    {
        // A booking is never claimed before its minute: a run that started
        // early waits for it, and one too early leaves it for the next run.
        for (var wait = item.DueUtc - clock.GetUtcNow(); wait > TimeSpan.Zero; wait = item.DueUtc - clock.GetUtcNow())
        {
            if (wait > ScheduledMail.EarlyRun) return;
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(wait.TotalMilliseconds)), clock, cancellationToken);
        }
        if (!await store.ClaimAsync(item, cancellationToken)) return;
        var (state, reason, holds) = await DispatchAsync(item, cancellationToken);
        await store.FinishAsync(item.Id, checked(item.Version + 1), state, reason, holds, cancellationToken);
    }

    private async Task<(ScheduledMailState State, string? Reason, IReadOnlyList<string> Holds)> DispatchAsync(ScheduledMail item, CancellationToken cancellationToken)
    {
        if (item.Unreadable) return (ScheduledMailState.Review, ScheduledMailReasons.Unreadable, []);
        var expired = false;
        IReadOnlyList<string> holds = [];
        async Task CheckAsync(CancellationToken token)
        {
            // The minute is read after the holds lookup, which can take
            // seconds: a repeated write must not be let out by a clock sampled
            // before it.
            holds = await store.HoldReasonsAsync(item, token);
            expired = clock.GetUtcNow() - item.DueUtc >= ScheduledMail.Window;
            if (expired || holds.Count > 0)
                throw new ReportSendNotReadyException("Scheduled e-mail requires review.");
        }

        try
        {
            await CheckAsync(cancellationToken);
            var command = item.Mail with { ScheduleId = item.Id, ScheduleVersion = checked(item.Version + 1), CheckSchedule = CheckAsync };
            var operation = item.Report is null
                ? await mail.SendAsync(command, cancellationToken)
                : await reports.DispatchAsync(new(new(command, item.Report, item.Second), item.IsInitial), cancellationToken);
            if (holds.Count == 0 && operation.State == StaffMailState.Failed
                && operation.FailureCode?.StartsWith("graph_rejected_", StringComparison.Ordinal) != true)
                holds = await store.HoldReasonsAsync(item, cancellationToken);
            if (!expired && holds.Count == 0 && item.Report is not null && operation.FailureCode == "report_not_ready")
                holds = [ScheduledMailReasons.Report];
            return operation.State switch
            {
                StaffMailState.Submitted or StaffMailState.Sent => (ScheduledMailState.Accepted, null, []),
                StaffMailState.Failed => (ScheduledMailState.Review,
                    expired ? ScheduledMailReasons.TimePassed :
                    operation.FailureCode?.StartsWith("graph_rejected_", StringComparison.Ordinal) == true
                        ? ScheduledMailReasons.Refused : holds.Count > 0 ? null : ScheduledMailReasons.NotSent, holds),
                StaffMailState.Unknown or StaffMailState.Cancelled when ScheduledMailRecovery.ProvedPreSend(
                    operation.AttemptStage, operation.DraftImmutableId, operation.SubmittedAtUtc) =>
                    (ScheduledMailState.Review, ScheduledMailReasons.NotSent, []),
                _ => (ScheduledMailState.Unknown, null, [])
            };
        }
        catch (ReportSendNotReadyException)
        {
            if (!expired && holds.Count == 0 && item.Report is not null) holds = [ScheduledMailReasons.Report];
            return (ScheduledMailState.Review, expired ? ScheduledMailReasons.TimePassed : null, holds);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or StaffAuthorizationException or ArgumentException)
        {
            if (holds.Count == 0) holds = await store.HoldReasonsAsync(item, cancellationToken);
            return (ScheduledMailState.Review, expired ? ScheduledMailReasons.TimePassed : null, holds);
        }
        catch (StaffMailOutcomeUnknownException error) when (ScheduledMailRecovery.ProvedPreSend(
            error.Operation.AttemptStage, error.Operation.DraftImmutableId, error.Operation.SubmittedAtUtc))
        {
            return (ScheduledMailState.Review, ScheduledMailReasons.NotSent, []);
        }
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Never replay a provider attempt whose outcome may be unknown.
            return (ScheduledMailState.Unknown, null, []);
        }
    }
}
