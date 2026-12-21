using Pegasus.Core.Actors;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake.Unidentified;

namespace Pegasus.Core.Intake;

/// <summary>The one record a note belongs to, even after a merge.</summary>
public sealed record IntakeRecord
{
    private IntakeRecord(Guid id, bool vehicleImages)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("An identifier is required.", nameof(id));
        }

        if (vehicleImages)
        {
            ImageIntakeId = id;
        }
        else
        {
            UnidentifiedItemId = id;
        }
    }

    public Guid? ImageIntakeId { get; }
    public Guid? UnidentifiedItemId { get; }

    public static IntakeRecord VehicleImages(Guid id) => new(id, vehicleImages: true);
    public static IntakeRecord Unidentified(Guid id) => new(id, vehicleImages: false);
}

public sealed record AddIntakeRecordNoteRequest(
    IntakeRecord Record,
    ActionActor Actor,
    string OperationKey,
    string Note);

public interface IIntakeRecordTimelineStore
{
    Task AddAsync(
        AddIntakeRecordNoteRequest request,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken);

    Task<CaseTimelinePage> ListNotesAsync(IntakeRecord record, int page, CancellationToken cancellationToken);

    Task<IntakeRecordHistory> ListHistoryAsync(
        IntakeRecord record,
        IReadOnlyList<ImageVrmSuggestion> readings,
        int page,
        CancellationToken cancellationToken);
}

/// <summary>A reading belongs at the time it was made, even after a later decision.</summary>
public sealed record IntakeRecordEvent(
    DateTimeOffset OccurredAtUtc,
    ImageIntakeLifecycleEvent? Image = null,
    UnidentifiedHistoryEntry? Unidentified = null,
    ImageVrmSuggestion? Reading = null)
{
    public ActionActor? Actor => Image?.Actor ?? Unidentified?.Actor;
}

public sealed record IntakeRecordHistory(IReadOnlyList<IntakeRecordEvent> Items, int Total, int Page);

public sealed record IntakeRecordTimeline(
    CaseTimelinePage Notes,
    IntakeRecordHistory History,
    IReadOnlyDictionary<Guid, string> StaffNames)
{
    public static async Task<IntakeRecordTimeline> ReadAuthorsAsync(
        CaseTimelinePage notes,
        IntakeRecordHistory history,
        IStaffAccountQueries staffAccounts,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notes);
        ArgumentNullException.ThrowIfNull(history);
        var authors = notes.Items.Where(note => note.ActorKind == nameof(ActorKind.Staff)).Select(note => note.Actor)
            .Concat(history.Items.Where(entry => entry.Actor?.Kind == ActorKind.Staff)
                .Select(entry => entry.Actor!.SubjectId));
        var names = await ActorDisplayNames.ResolveStaffNamesAsync(
            staffAccounts, authors.Where(id => Guid.TryParse(id, out _)).Select(id => Guid.Parse(id)), cancellationToken);
        return new(notes, history, names);
    }

    public string Author(ActorKind kind, string subjectId) => ActorDisplayNames.Resolve(kind, subjectId, StaffNames);
}

/// <summary>A staff or Automation note needs no edit lease and never changes the record's version.</summary>
public sealed class AddIntakeRecordNote(IIntakeRecordTimelineStore store, TimeProvider timeProvider)
{
    public Task ExecuteAsync(AddIntakeRecordNoteRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Record);
        ArgumentNullException.ThrowIfNull(request.Actor);
        StaffAuthorization.Require(request.Actor, StaffAccessRight.PerformCasework);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.OperationKey);
        var key = request.OperationKey.Trim();
        if (key.Length > 100)
        {
            throw new ArgumentException("The operation key is too long.", nameof(request));
        }

        return store.AddAsync(
            request with { Note = AddCaseNote.Normalize(request.Note, nameof(request)), OperationKey = key },
            timeProvider.GetUtcNow(),
            cancellationToken);
    }
}
