using Pegasus.Core.Identity;
using Pegasus.Core.Operations;

namespace Pegasus.Core.Tests.Operations;

public sealed class StaffRundownsTests
{
    private const string Mailbox = "desk@example.test";

    private static readonly DateTimeOffset Now = new(2027, 1, 4, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset WindowEnd = Now.AddMinutes(-5);
    private static readonly Guid StaffId = Guid.NewGuid();
    private static readonly ActionActor Staff = ActionActor.Staff(StaffId, [StaffRole.User]);

    [Fact]
    public async Task ASourceNeverRecordedHasNoTimeAndAWindowThatEndsFiveMinutesBeforeNow()
    {
        var store = new Store { MailboxRead = new(Now.AddMinutes(-2), Failed: true) };
        var rundowns = Rundowns(store);

        Assert.Equal(
            new StaffRundown(Mailbox, null, null, WindowEnd, Now.AddMinutes(-2), MailboxReadFailed: true),
            await rundowns.GetAsync(Staff, Mailbox));

        // WhatsApp is no mailbox, so no mailbox's last read is given with it.
        Assert.Equal(
            new StaffRundown("whatsapp", null, null, WindowEnd, null, MailboxReadFailed: false),
            await rundowns.GetAsync(Staff, "whatsapp"));
        Assert.Equal(Mailbox, Assert.Single(store.MailboxReads));
    }

    [Fact]
    public async Task AMailboxNeverReadHasNoLastReadAndNoFailure()
    {
        var read = await Rundowns(new Store()).GetAsync(Staff, Mailbox);

        Assert.Null(read.MailboxLastReadAtUtc);
        Assert.False(read.MailboxReadFailed);
    }

    [Fact]
    public async Task TheFirstRecordStoresTheTimeAndTheNextReadAnswersIt()
    {
        var rundowns = Rundowns(new Store());

        var recorded = await rundowns.RecordAsync(Staff, Mailbox, Now.AddDays(-1), WindowEnd);

        Assert.Equal(new StaffRundownRecorded(Mailbox, WindowEnd, Now, Moved: true), recorded);
        var read = await rundowns.GetAsync(Staff, Mailbox);
        Assert.Equal(WindowEnd, read.CoveredToUtc);
        Assert.Equal(Now, read.RecordedAtUtc);
    }

    [Theory]
    [InlineData(-60, -30, true, "starts where the last one ended")]
    [InlineData(-90, -30, true, "starts before the last one ended")]
    [InlineData(-59, -30, false, "starts after the last one ended")]
    [InlineData(-90, -60, false, "ends where the last one ended")]
    [InlineData(-120, -61, false, "ends before the last one ended")]
    public async Task ALaterRecordMovesTheTimeOnlyForwardAndLeavesNoGap(
        int fromMinutes, int coveredToMinutes, bool moves, string window)
    {
        var stored = Now.AddMinutes(-60);
        var storedAt = Now.AddMinutes(-50);
        var store = new Store();
        store.Markers[(StaffId, Mailbox)] = new(stored, storedAt);

        var recorded = await Rundowns(store).RecordAsync(
            Staff, Mailbox, Now.AddMinutes(fromMinutes), Now.AddMinutes(coveredToMinutes));

        Assert.True(recorded.Moved == moves, $"A rundown that {window}: moved is {recorded.Moved}.");
        Assert.Equal(moves ? Now.AddMinutes(coveredToMinutes) : stored, recorded.CoveredToUtc);
        Assert.Equal(moves ? Now : storedAt, recorded.RecordedAtUtc);
    }

    [Fact]
    public async Task ARecordThatStartsAfterItEndsIsRefused()
    {
        var store = new Store();

        var refused = await Assert.ThrowsAsync<ArgumentException>(
            () => Rundowns(store).RecordAsync(Staff, Mailbox, WindowEnd, WindowEnd.AddTicks(-1)));

        Assert.StartsWith("fromUtc is later than coveredToUtc.", refused.Message, StringComparison.Ordinal);
        Assert.Empty(store.Markers);
    }

    [Fact]
    public async Task ARecordMayReachFiveMinutesBeforeNowAndNoLater()
    {
        var store = new Store();
        var rundowns = Rundowns(store);

        var refused = await Assert.ThrowsAsync<ArgumentException>(
            () => rundowns.RecordAsync(Staff, Mailbox, Now.AddDays(-1), WindowEnd.AddTicks(1)));
        Assert.StartsWith(
            "coveredToUtc is later than five minutes before now.", refused.Message, StringComparison.Ordinal);
        Assert.Empty(store.Markers);

        Assert.True((await rundowns.RecordAsync(Staff, Mailbox, Now.AddDays(-1), WindowEnd)).Moved);
    }

    [Theory]
    [InlineData("closed@example.test")]
    [InlineData("teams")]
    [InlineData(" ")]
    public async Task ASourceThatIsNeitherWhatsAppNorAReceivingApprovedMailboxIsRefused(string source)
    {
        var store = new Store();
        var rundowns = Rundowns(store);

        var getRefused = await Assert.ThrowsAsync<ArgumentException>(() => rundowns.GetAsync(Staff, source));
        Assert.StartsWith(
            "source is not whatsapp or a Receiving approved mailbox.",
            getRefused.Message,
            StringComparison.Ordinal);
        var recordRefused = await Assert.ThrowsAsync<ArgumentException>(
            () => rundowns.RecordAsync(Staff, source, Now.AddDays(-1), WindowEnd));
        Assert.StartsWith(
            "source is not whatsapp or a Receiving approved mailbox.",
            recordRefused.Message,
            StringComparison.Ordinal);
        Assert.Empty(store.Markers);
    }

    [Fact]
    public async Task ASourceIsKeptInOneSpelling()
    {
        var store = new Store();
        var rundowns = Rundowns(store);

        Assert.Equal(
            Mailbox, (await rundowns.RecordAsync(Staff, " Desk@Example.test ", Now.AddDays(-1), WindowEnd)).Source);
        Assert.Equal(
            "whatsapp", (await rundowns.RecordAsync(Staff, " WhatsApp ", Now.AddDays(-1), WindowEnd)).Source);

        Assert.Equal(
            [Mailbox, "whatsapp"],
            store.Markers.Keys.Select(key => key.Source).Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task OnePersonsTimeIsNotAnothers()
    {
        var rundowns = Rundowns(new Store());
        var colleague = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
        await rundowns.RecordAsync(Staff, Mailbox, Now.AddDays(-1), WindowEnd);

        Assert.Null((await rundowns.GetAsync(colleague, Mailbox)).CoveredToUtc);
        var earlier = Now.AddHours(-3);
        Assert.True((await rundowns.RecordAsync(colleague, Mailbox, Now.AddDays(-1), earlier)).Moved);
        Assert.Equal(WindowEnd, (await rundowns.GetAsync(Staff, Mailbox)).CoveredToUtc);
        Assert.Equal(earlier, (await rundowns.GetAsync(colleague, Mailbox)).CoveredToUtc);
    }

    [Fact]
    public async Task OnlyAMemberOfStaffHasRundowns()
    {
        var store = new Store();
        var rundowns = Rundowns(store);
        foreach (var actor in new[] { ActionActor.Automation("pegasus-automation"), ActionActor.Principal(Guid.NewGuid()) })
        {
            await Assert.ThrowsAsync<StaffAuthorizationException>(() => rundowns.GetAsync(actor, Mailbox));
            await Assert.ThrowsAsync<StaffAuthorizationException>(
                () => rundowns.RecordAsync(actor, Mailbox, Now.AddDays(-1), WindowEnd));
        }

        Assert.Empty(store.Markers);
    }

    private static StaffRundowns Rundowns(Store store) =>
        new(store, new ReceivingMailbox(), new FixedClock(Now));

    private sealed class ReceivingMailbox : IApprovedMailboxPolicy
    {
        public Task<bool> IsApprovedAsync(
            string mailboxAddress,
            ApprovedMailboxRouteScope routeScope,
            CancellationToken cancellationToken) =>
            Task.FromResult(mailboxAddress == Mailbox && routeScope == ApprovedMailboxRouteScope.Incoming);
    }

    private sealed class Store : IStaffRundownStore
    {
        public Dictionary<(Guid StaffId, string Source), StaffRundownMarker> Markers { get; } = [];

        public StaffRundownMailboxRead? MailboxRead { get; init; }

        public List<string> MailboxReads { get; } = [];

        public Task<StaffRundownMarker?> FindAsync(
            Guid staffId, string source, CancellationToken cancellationToken) =>
            Task.FromResult(Markers.GetValueOrDefault((staffId, source)));

        public Task<StaffRundownMailboxRead?> FindMailboxReadAsync(
            string mailboxAddress, CancellationToken cancellationToken)
        {
            MailboxReads.Add(mailboxAddress);
            return Task.FromResult(MailboxRead);
        }

        public Task<StaffRundownRecorded> RecordAsync(
            Guid staffId,
            string source,
            DateTimeOffset fromUtc,
            DateTimeOffset coveredToUtc,
            DateTimeOffset recordedAtUtc,
            CancellationToken cancellationToken)
        {
            var stored = Markers.GetValueOrDefault((staffId, source));
            var moved = StaffRundownPolicy.Moves(stored?.CoveredToUtc, fromUtc, coveredToUtc);
            var marker = moved || stored is null ? new StaffRundownMarker(coveredToUtc, recordedAtUtc) : stored;
            Markers[(staffId, source)] = marker;
            return Task.FromResult(
                new StaffRundownRecorded(source, marker.CoveredToUtc, marker.RecordedAtUtc, moved));
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
