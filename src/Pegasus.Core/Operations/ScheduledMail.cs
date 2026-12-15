using System.Globalization;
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
    internal static TimeSpan Window => TimeSpan.FromMinutes(1);
}

public interface IScheduledMailStore
{
    Task BookAsync(ScheduledMail item, CancellationToken cancellationToken);
    Task<IReadOnlyList<ScheduledMail>> ListAsync(Guid caseId, CancellationToken cancellationToken);
    Task<bool> ChangeAsync(Guid caseId, Guid id, long version, DateTimeOffset? dueUtc, CancellationToken cancellationToken);
    Task<IReadOnlyList<ScheduledMail>> DueAsync(DateTimeOffset now, ScheduledMailCursor? after, CancellationToken cancellationToken);
    Task<bool> ClaimAsync(ScheduledMail item, CancellationToken cancellationToken);
    Task<bool> CurrentAsync(Guid caseId, long caseVersion, CancellationToken cancellationToken);
    Task FinishAsync(Guid id, long claimedVersion, ScheduledMailState state, string? reasonCode, CancellationToken cancellationToken);
    Task RecoverExpiredAsync(DateTimeOffset now, CancellationToken cancellationToken);
}

public sealed record ScheduledMailCursor(DateTimeOffset DueUtc, Guid Id);

public static class ScheduledMailReasons
{
    public const string TimePassed = "time_passed";
    public const string Unreadable = "unreadable";
    public const string NotSent = "not_sent";
    public const string Refused = "refused";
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
        var items = await store.ListAsync(caseId, cancellationToken);
        var now = clock.GetUtcNow();
        return [.. items.Select(item => item.State == ScheduledMailState.Dispatching
            && now - item.DueUtc >= ScheduledMail.Window
                ? item with { State = ScheduledMailState.Unknown }
                : item)];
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
        var cutoff = clock.GetUtcNow();
        await store.RecoverExpiredAsync(cutoff, cancellationToken);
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
        if (item.DueUtc > clock.GetUtcNow() || !await store.ClaimAsync(item, cancellationToken)) return;
        var (state, reason) = await DispatchAsync(item, cancellationToken);
        await store.FinishAsync(item.Id, checked(item.Version + 1), state, reason, cancellationToken);
    }

    private async Task<(ScheduledMailState State, string? Reason)> DispatchAsync(ScheduledMail item, CancellationToken cancellationToken)
    {
        if (item.Unreadable) return (ScheduledMailState.Review, ScheduledMailReasons.Unreadable);
        var expired = false;
        async Task CheckAsync(CancellationToken token)
        {
            expired = clock.GetUtcNow() - item.DueUtc >= ScheduledMail.Window;
            if (expired || !await store.CurrentAsync(item.CaseId, item.CaseVersion, token))
                throw new ReportSendNotReadyException("Scheduled email requires review.");
        }

        try
        {
            await CheckAsync(cancellationToken);
            var command = item.Mail with { ScheduleId = item.Id, ScheduleVersion = checked(item.Version + 1), CheckSchedule = CheckAsync };
            var operation = item.Report is null
                ? await mail.SendAsync(command, cancellationToken)
                : await reports.DispatchAsync(new(new(command, item.Report, item.Second), item.IsInitial), cancellationToken);
            return operation.State switch
            {
                StaffMailState.Submitted or StaffMailState.Sent => (ScheduledMailState.Accepted, null),
                StaffMailState.Failed => (ScheduledMailState.Review,
                    expired ? ScheduledMailReasons.TimePassed :
                    operation.FailureCode?.StartsWith("graph_rejected_", StringComparison.Ordinal) == true
                        ? ScheduledMailReasons.Refused : ScheduledMailReasons.NotSent),
                StaffMailState.Unknown or StaffMailState.Cancelled when ScheduledMailRecovery.ProvedPreSend(
                    operation.AttemptStage, operation.DraftImmutableId, operation.SubmittedAtUtc) =>
                    (ScheduledMailState.Review, ScheduledMailReasons.NotSent),
                _ => (ScheduledMailState.Unknown, null)
            };
        }
        catch (Exception error) when (error is ReportSendNotReadyException or UnauthorizedAccessException
            or StaffAuthorizationException or ArgumentException)
        {
            return (ScheduledMailState.Review, expired ? ScheduledMailReasons.TimePassed : null);
        }
        catch (StaffMailOutcomeUnknownException error) when (ScheduledMailRecovery.ProvedPreSend(
            error.Operation.AttemptStage, error.Operation.DraftImmutableId, error.Operation.SubmittedAtUtc))
        {
            return (ScheduledMailState.Review, ScheduledMailReasons.NotSent);
        }
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Never replay a provider attempt whose outcome may be unknown.
            return (ScheduledMailState.Unknown, null);
        }
    }
}
