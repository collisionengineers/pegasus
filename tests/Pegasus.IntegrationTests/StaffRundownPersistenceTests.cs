using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Operations;

namespace Pegasus.IntegrationTests;

[Trait("Category", "SqlServer")]
public sealed class StaffRundownPersistenceTests
{
    private const string MailboxId = "instructions";
    private const string Mailbox = "instructions@collisionengineers.co.uk";

    private static readonly DateTimeOffset Start = new(2031, 5, 6, 9, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// The time is one person's for one source: another source's and a
    /// colleague's are separate. It moves forward only and leaves no gap, and
    /// the answer is the row as stored.
    /// </summary>
    [Fact]
    public async Task TheTimeIsKeptPerPersonAndSourceMovesForwardOnlyAndLeavesNoGap()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IStaffRundownStore>();
        var person = Guid.NewGuid();
        var colleague = Guid.NewGuid();
        var first = Start.AddHours(1);
        var firstRecordedAt = first.AddMinutes(6);

        Assert.Null(await store.FindAsync(person, Mailbox, default));
        Assert.Equal(
            new StaffRundownRecorded(Mailbox, first, firstRecordedAt, Moved: true),
            await store.RecordAsync(person, Mailbox, Start, first, firstRecordedAt, default));
        Assert.Equal(new StaffRundownMarker(first, firstRecordedAt), await store.FindAsync(person, Mailbox, default));
        Assert.Null(await store.FindAsync(person, StaffRundownPolicy.WhatsAppSource, default));
        Assert.Null(await store.FindAsync(colleague, Mailbox, default));

        // A window that starts after the stored time, and one that does not reach past it, leave it.
        var unmoved = new StaffRundownRecorded(Mailbox, first, firstRecordedAt, Moved: false);
        Assert.Equal(
            unmoved,
            await store.RecordAsync(person, Mailbox, first.AddTicks(1), first.AddHours(2), first.AddHours(3), default));
        Assert.Equal(
            unmoved,
            await store.RecordAsync(person, Mailbox, Start, first, first.AddHours(3), default));
        Assert.Equal(new StaffRundownMarker(first, firstRecordedAt), await store.FindAsync(person, Mailbox, default));

        var second = first.AddHours(2);
        Assert.Equal(
            new StaffRundownRecorded(Mailbox, second, second.AddMinutes(6), Moved: true),
            await store.RecordAsync(person, Mailbox, first, second, second.AddMinutes(6), default));
        Assert.Equal(
            1, await database.ScalarAsync<int>($"SELECT COUNT(*) FROM StaffRundowns WHERE StaffId = '{person:D}'"));
    }

    /// <summary>
    /// Records of one marker made at once queue on its row, or on the gap its
    /// first record fills: none fails, and the latest time stands.
    /// </summary>
    [Fact]
    public async Task RecordsMadeAtOnceEndAtTheLaterTime()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var person = Guid.NewGuid();
        var recordedAt = Start.AddHours(3);

        await Task.WhenAll(Enumerable.Range(1, 8).Select(async minutes =>
        {
            await using var scope = database.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IStaffRundownStore>().RecordAsync(
                person, Mailbox, Start, Start.AddMinutes(minutes), recordedAt, default);
        }));

        await using var read = database.CreateAsyncScope();
        var marker = await read.ServiceProvider.GetRequiredService<IStaffRundownStore>()
            .FindAsync(person, Mailbox, default);
        Assert.Equal(new StaffRundownMarker(Start.AddMinutes(8), recordedAt), marker);
    }

    /// <summary>The last read is the source mailbox's own, whatever the other mailboxes' are.</summary>
    [Fact]
    public async Task AMailboxsLastReadIsItsOwn()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IStaffRundownStore>();
        Assert.Null(await store.FindMailboxReadAsync(Mailbox, default));

        const string other = "other@example.invalid";
        await using (var context = await database.CreateContextAsync())
        {
            var stopped = await TestMailboxId.EnsureApprovedAsync(context, MailboxId, Mailbox, Start.AddDays(-1));
            var current = await TestMailboxId.EnsureApprovedAsync(
                context, "other-approved-mailbox", other, Start.AddDays(-1));
            context.ApprovedInboxPollStates.Add(new()
            {
                ApprovedMailboxId = stopped,
                MailboxAddress = Mailbox,
                ScopeFingerprint = new string('A', 64),
                ActivatedAtUtc = Start.AddDays(-1),
                DueAtUtc = Start,
                LastCompletedAtUtc = Start.AddHours(-4),
                LastFailureCode = "mailbox_unavailable"
            });
            context.ApprovedInboxPollStates.Add(new()
            {
                ApprovedMailboxId = current,
                MailboxAddress = other,
                ScopeFingerprint = new string('A', 64),
                ActivatedAtUtc = Start.AddDays(-1),
                DueAtUtc = Start,
                LastCompletedAtUtc = Start
            });
            await context.SaveChangesAsync();
        }

        Assert.Equal(
            new StaffRundownMailboxRead(Start.AddHours(-4), Failed: true),
            await store.FindMailboxReadAsync(Mailbox, default));
        Assert.Equal(
            new StaffRundownMailboxRead(Start, Failed: false),
            await store.FindMailboxReadAsync(other, default));
    }
}
