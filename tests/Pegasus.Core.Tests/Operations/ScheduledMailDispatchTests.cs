using Pegasus.Core.Identity;
using Pegasus.Core.Operations;

namespace Pegasus.Core.Tests.Operations;

/// <summary>
/// The Worker's every-minute timer can fire a few milliseconds before the
/// minute. A booking still goes in its minute, and never before it.
/// </summary>
public sealed class ScheduledMailDispatchTests
{
    private static readonly DateTimeOffset Due = new(2026, 12, 16, 14, 30, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(3)]
    [InlineData(5000)]
    public async Task AnEarlyRunSendsInTheBookedMinuteAndTheNextRunLeavesItAlone(int millisecondsEarly)
    {
        var clock = new SteppingTime(Due.AddMilliseconds(-millisecondsEarly));
        var store = new Store(Booking());
        var send = new Send(clock);
        var worker = new DispatchScheduledMail(store, send, null!, clock);

        await worker.ExecuteAsync(CancellationToken.None);
        clock.Now = Due.AddMilliseconds(60004);
        await worker.ExecuteAsync(CancellationToken.None);

        Assert.Equal(Due, Assert.Single(send.SentAt));
        Assert.Equal(ScheduledMailState.Accepted, store.Outcome);
        Assert.Null(store.Reason);
    }

    [Fact]
    public async Task ARunMoreThanFiveSecondsEarlyLeavesTheBookingForTheNextRun()
    {
        var clock = new SteppingTime(Due.AddMilliseconds(-5001));
        var store = new Store(Booking());
        var send = new Send(clock);
        var worker = new DispatchScheduledMail(store, send, null!, clock);

        await worker.ExecuteAsync(CancellationToken.None);
        Assert.Empty(send.SentAt);
        Assert.Null(store.Outcome);

        clock.Now = Due.AddMilliseconds(54999);
        await worker.ExecuteAsync(CancellationToken.None);
        Assert.Equal(Due.AddMilliseconds(54999), Assert.Single(send.SentAt));
        Assert.Equal(ScheduledMailState.Accepted, store.Outcome);
    }

    [Fact]
    public async Task ABookingStillWaitingAMinuteAfterItsTimeIsNotSent()
    {
        var clock = new SteppingTime(Due.AddMilliseconds(60004));
        var store = new Store(Booking());
        var send = new Send(clock);

        await new DispatchScheduledMail(store, send, null!, clock).ExecuteAsync(CancellationToken.None);

        Assert.Empty(send.SentAt);
        Assert.Equal(ScheduledMailState.Review, store.Outcome);
        Assert.Equal(ScheduledMailReasons.TimePassed, store.Reason);
    }

    [Fact]
    public async Task AStaleDispatchInTheBatchedReportReadIsPresentedAsUnknown()
    {
        var booking = Booking();
        booking = booking with
        {
            State = ScheduledMailState.Dispatching,
            DueUtc = Due,
            Mail = booking.Mail with { Purpose = StaffMailPurpose.CaseReport }
        };
        var store = new Store(booking);
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

        var listed = await new ScheduleMail(store, new SteppingTime(Due.Add(ScheduledMail.Window)))
            .ListOpenReportsAsync(actor, [booking.CaseId], CancellationToken.None);

        Assert.Equal(ScheduledMailState.Unknown, Assert.Single(listed).State);
    }

    private static ScheduledMail Booking()
    {
        var mail = new StaffMailSendCommand(
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]), Guid.NewGuid(), 1,
            StaffMailPurpose.GeneralCorrespondence, Guid.NewGuid(), 1, StaffMailComposeMode.New, null,
            [new("recipient@example.invalid", null)], [], "Subject", "Body", [], "scheduled-key");
        return new(Guid.NewGuid(), mail.ContextId, 1, Due, 1, ScheduledMailState.Pending, mail);
    }

    /// <summary>One Pending booking that the store hands out while it is due by the run's cutoff.</summary>
    private sealed class Store(ScheduledMail item) : IScheduledMailStore
    {
        public ScheduledMailState? Outcome { get; private set; }
        public string? Reason { get; private set; }

        public Task<IReadOnlyList<ScheduledMail>> DueAsync(DateTimeOffset now, ScheduledMailCursor? after, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ScheduledMail>>(after is null && Outcome is null && item.DueUtc <= now ? [item] : []);
        public Task<bool> ClaimAsync(ScheduledMail claimed, CancellationToken cancellationToken) =>
            Task.FromResult(Outcome is null);
        public Task<IReadOnlyList<string>> HoldReasonsAsync(ScheduledMail selected, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<string>>([]);
        public Task FinishAsync(Guid id, long claimedVersion, ScheduledMailState state, string? reasonCode,
            IReadOnlyList<string> holdReasons, CancellationToken cancellationToken)
        {
            Outcome = state;
            Reason = reasonCode;
            return Task.CompletedTask;
        }
        public Task RecoverExpiredAsync(DateTimeOffset now, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task BookAsync(ScheduledMail booking, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<ScheduledMail>> ListAsync(Guid caseId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<ScheduledMail>>(caseId == item.CaseId ? [item] : []);
        public Task<IReadOnlyList<ScheduledMail>> ListOpenReportsAsync(IReadOnlyCollection<Guid> caseIds, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<ScheduledMail>>(caseIds.Contains(item.CaseId) && item.Mail.Purpose == StaffMailPurpose.CaseReport ? [item] : []);
        public Task<ScheduledMailWorkPage> ListWorkAsync(string? search, int page, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> RequestCheckAsync(Guid caseId, Guid id, long version, DateTimeOffset nowUtc, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> ChangeAsync(Guid caseId, Guid id, long version, DateTimeOffset? dueUtc, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    /// <summary>Records when each send passed the booking's own minute check, as the engine asks it before the send.</summary>
    private sealed class Send(TimeProvider clock) : IStaffMailSend
    {
        public List<DateTimeOffset> SentAt { get; } = [];

        public async Task<StaffMailOperation> SendAsync(StaffMailSendCommand command, CancellationToken cancellationToken)
        {
            await command.CheckSchedule!(cancellationToken);
            SentAt.Add(clock.GetUtcNow());
            return new StaffMailOperation(Guid.NewGuid(), StaffMailState.Submitted, StaffMailAttemptStage.ObserveSent, 3,
                clock.GetUtcNow(), clock.GetUtcNow(), null, null, Guid.NewGuid(), 1, new string('A', 64), null, null,
                command.Purpose, command.ContextId, command.ExpectedContextVersion, null);
        }
        public Task<StaffMailOperation?> GetAsync(ActionActor actor, Guid operationId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StaffMailOperation?> GetLatestForOriginalAsync(ActionActor actor, Guid retainedMessageId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StaffMailOperation> CancelAsync(ActionActor actor, Guid operationId, long expectedVersion, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    /// <summary>A clock whose timers fire at once, moving the clock on by their wait.</summary>
    private sealed class SteppingTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime != Timeout.InfiniteTimeSpan)
            {
                Now += dueTime;
                callback(state);
            }
            return new FiredTimer();
        }

        private sealed class FiredTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => false;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
