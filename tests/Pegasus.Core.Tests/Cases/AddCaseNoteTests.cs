using Pegasus.Core.Cases;
using Pegasus.Core.Identity;

namespace Pegasus.Core.Tests.Cases;

public sealed class AddCaseNoteTests
{
    private static readonly ActionActor Staff =
        ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);

    [Fact]
    public async Task AStaffNoteIsRecordedAgainstTheCase()
    {
        var store = new RecordingStore();
        await Command(store).ExecuteAsync(
            new(Guid.NewGuid(), Staff, "note-1", "  Called the bodyshop; awaiting the estimate.  "),
            CancellationToken.None);

        Assert.Equal("Called the bodyshop; awaiting the estimate.", store.Last!.Note);
    }

    [Fact]
    public async Task AnEmptyNoteIsRefused() =>
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Command(new RecordingStore()).ExecuteAsync(
                new(Guid.NewGuid(), Staff, "note-2", "   "),
                CancellationToken.None));

    [Fact]
    public async Task AnOverlongNoteIsRefused() =>
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Command(new RecordingStore()).ExecuteAsync(
                new(Guid.NewGuid(), Staff, "note-3", new string('n', AddCaseNote.MaximumLength + 1)),
                CancellationToken.None));

    /// <summary>
    /// The Automation Actor holds casework rights like staff, and does
    /// anything a staff member can (operator, 7 October 2026): it notes the
    /// Case as staff do.
    /// </summary>
    [Fact]
    public async Task AnAutomationActorMayWriteANote()
    {
        var store = new RecordingStore();

        await Command(store).ExecuteAsync(
            new(Guid.NewGuid(), ActionActor.Automation("automation"), "note-4", "A note."),
            CancellationToken.None);

        Assert.Equal(ActorKind.Automation, store.Last?.Actor.Kind);
        Assert.Equal("A note.", store.Last?.Note);
    }

    /// <summary>
    /// The one kind admitted beside Staff (operator decision, 2026-08-28): the
    /// instructing Principal's own words about this job, written onto the case
    /// its instruction created.
    /// </summary>
    [Fact]
    public async Task APrincipalMayWriteTheNoteItSubmittedWithItsInstruction()
    {
        var store = new RecordingStore();

        await Command(store).ExecuteAsync(
            new(Guid.NewGuid(), ActionActor.Principal(Guid.NewGuid()), "note-5", "Vehicle is at the repairer."),
            CancellationToken.None);

        Assert.Equal(ActorKind.Principal, store.Last?.Actor.Kind);
    }

    /// <summary>
    /// A photo link's settle writes the sender's note as system work (docs/product/photo-capture.md;
    /// operator, 9 November 2026): the one note the system writes in a
    /// person's words, recorded under the system worker that wrote it.
    /// </summary>
    [Fact]
    public async Task ASystemWorkerWritesAPhotoLinksNoteUnderSystemWork()
    {
        var store = new RecordingStore();

        await Command(store).ExecuteAsync(
            new(Guid.NewGuid(), ActionActor.SystemWorker("photo-capture-settle"), "note-6", "Customer's note (photo link): the boot does not close."),
            CancellationToken.None);

        Assert.Equal(ActorKind.SystemWorker, store.Last?.Actor.Kind);
        Assert.Equal("photo-capture-settle", store.Last?.Actor.SubjectId);
    }

    /// <summary>
    /// A pin is casework (operator, 21 December 2026: "Allow the Automation Actor"): staff and
    /// the Automation Actor pin a note as they add it, and the Principal and system actors,
    /// which hold no casework right, keep their notes without a pin.
    /// </summary>
    [Fact]
    public async Task AStaffMemberAndTheAutomationActorPinANoteAsTheyAddItAndOtherActorsDoNot()
    {
        var store = new RecordingStore();

        foreach (var actor in new[] { ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]), ActionActor.Automation("automation-client") })
        {
            await Command(store).ExecuteAsync(
                new(Guid.NewGuid(), actor, "pin-" + actor.Kind, "Pin me.") { Pin = true }, CancellationToken.None);
            Assert.True(store.Last?.Pin);
            Assert.Equal(actor.Kind, store.Last?.Actor.Kind);
        }

        store.Last = null;
        foreach (var actor in new[] { ActionActor.Principal(Guid.NewGuid()), ActionActor.SystemWorker("photo-capture-settle") })
        {
            await Assert.ThrowsAsync<StaffAuthorizationException>(() => Command(store).ExecuteAsync(
                new(Guid.NewGuid(), actor, "no-pin-" + actor.Kind, "Pin me.") { Pin = true }, CancellationToken.None));
        }

        Assert.Null(store.Last);
    }

    /// <summary>Unpinning and pinning an existing note are casework too.</summary>
    [Fact]
    public async Task APinOrUnpinOfAnExistingNoteTakesCaseworkAndTheCaseAndKey()
    {
        var store = new RecordingStore();
        var pin = new SetCaseNotePin(store, TimeProvider.System);
        var caseId = Guid.NewGuid();

        await pin.ExecuteAsync(new(caseId, Guid.NewGuid(), ActionActor.Automation("automation-client"), "pin", true), CancellationToken.None);
        await Assert.ThrowsAsync<StaffAuthorizationException>(() => pin.ExecuteAsync(
            new(caseId, Guid.NewGuid(), ActionActor.Principal(Guid.NewGuid()), "pin", true), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => pin.ExecuteAsync(
            new(Guid.Empty, Guid.NewGuid(), ActionActor.Automation("automation-client"), "pin", true), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => pin.ExecuteAsync(
            new(caseId, Guid.NewGuid(), ActionActor.Automation("automation-client"), "", true), CancellationToken.None));

        Assert.Equal(1, store.Pins);
    }

    private static AddCaseNote Command(ICaseNoteStore store) => new(store, TimeProvider.System);

    private sealed class RecordingStore : ICaseNoteStore
    {
        internal AddCaseNoteRequest? Last { get; set; }

        internal int Pins { get; private set; }

        public Task SetPinnedAsync(
            SetCaseNotePinRequest request,
            DateTimeOffset occurredAtUtc,
            CancellationToken cancellationToken)
        {
            Pins++;
            return Task.CompletedTask;
        }

        public Task<Guid> AddAsync(
            AddCaseNoteRequest request,
            DateTimeOffset occurredAtUtc,
            CancellationToken cancellationToken)
        {
            Last = request;
            return Task.FromResult(Guid.NewGuid());
        }
    }
}
