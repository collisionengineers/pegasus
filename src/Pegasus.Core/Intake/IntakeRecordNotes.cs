using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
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

public interface IIntakeRecordNoteStore
{
    Task AddAsync(
        AddIntakeRecordNoteRequest request,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken);

    Task<CaseTimelinePage> ListAsync(IntakeRecord record, int page, CancellationToken cancellationToken);
}

/// <summary>A staff or Automation note needs no edit lease and never changes the record's version.</summary>
public sealed class AddIntakeRecordNote(IIntakeRecordNoteStore store, TimeProvider timeProvider)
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

    public static void RequireOpen(UnidentifiedState state)
    {
        if (state != UnidentifiedState.Open)
        {
            throw new UnidentifiedVersionConflictException();
        }
    }
}
