using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;

namespace Pegasus.Infrastructure.Persistence;

internal sealed class EfIntakeRecordTimelineStore(IDbContextFactory<PegasusDbContext> contextFactory)
    : IIntakeRecordTimelineStore
{
    public Task AddAsync(
        AddIntakeRecordNoteRequest request,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(
            token => AddOnceAsync(request, occurredAtUtc, token), cancellationToken);

    private async Task AddOnceAsync(
        AddIntakeRecordNoteRequest request,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken)
    {
        var actor = request.Actor;
        var actorKind = actor.Kind.ToString();
        var roles = actor.Roles.OrderBy(role => role).ToArray();
        var hash = CaseOperationReplay.Hash(JsonSerializer.Serialize(new
        {
            request.Record,
            actorKind,
            actor.SubjectId,
            roles,
            request.OperationKey,
            request.Note
        }));

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        // Serialize with the outcome on the owner itself. An exact retry of a note
        // that won the race still succeeds after the outcome, without writing again.
        var record = request.Record;
        var owner = await LockedIntakeRecord.ReadAsync(context, record, cancellationToken);
        var replay = await Notes(context, record)
            .Where(note => note.OperationKey == request.OperationKey)
            .Select(note => note.RequestHash)
            .SingleOrDefaultAsync(cancellationToken);
        if (replay is not null)
        {
            if (!CaseOperationReplay.FixedTimeEquals(replay, hash))
            {
                throw new InvalidOperationException("This operation key is already associated with a different note.");
            }

            return;
        }

        owner.RequireOpen();
        context.IntakeRecordNotes.Add(new()
        {
            Id = Guid.NewGuid(),
            ImageIntakeId = record.ImageIntakeId,
            UnidentifiedItemId = record.UnidentifiedItemId,
            Note = request.Note,
            ActorKind = actorKind,
            ActorSubjectId = actor.SubjectId,
            ActorRolesJson = JsonSerializer.Serialize(roles),
            ViaConnector = actor.ViaConnector,
            OccurredAtUtc = occurredAtUtc,
            OperationKey = request.OperationKey,
            RequestHash = hash
        });
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<CaseTimelinePage> ListNotesAsync(IntakeRecord record, int page, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var notes = Notes(context, record);
        var total = await notes.CountAsync(cancellationToken);
        if (total == 0)
        {
            return CaseTimelinePage.Empty;
        }

        page = CaseTimelinePage.Clamp(page, total);
        var entries = await notes
            .OrderByDescending(note => note.OccurredAtUtc)
            .ThenByDescending(note => note.Id)
            .Skip((page - 1) * CaseTimelinePage.Size)
            .Take(CaseTimelinePage.Size)
            .Select(note => new CaseHistoryEntry(
                AddCaseNote.EventType, note.ActorSubjectId, note.ActorKind, note.OccurredAtUtc, note.Note, 0, 0)
            {
                EntryId = note.Id,
                ViaConnector = note.ViaConnector
            })
            .ToArrayAsync(cancellationToken);
        return new(entries, total, page);
    }

    public async Task<IntakeRecordHistory> ListHistoryAsync(
        IntakeRecord record,
        IReadOnlyList<ImageVrmSuggestion> readings,
        int page,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        if (record.ImageIntakeId is { } id)
        {
            var events = context.ImageIntakeLifecycleEvents.AsNoTracking()
                .Where(row => row.ImageIntakeId == id)
                .OrderByDescending(row => row.OccurredAtUtc).ThenByDescending(row => row.Id);
            return await HistoryAsync(events, row => new(row.OccurredAtUtc, Image: EfImageIntakeStore.Map(row)),
                readings, page, cancellationToken);
        }

        var changes = context.Set<UnidentifiedHistoryEntity>().AsNoTracking()
            .Where(row => row.UnidentifiedItemId == record.UnidentifiedItemId)
            .OrderByDescending(row => row.OccurredAtUtc).ThenByDescending(row => row.Id);
        return await HistoryAsync(changes, row => new(row.OccurredAtUtc, Unidentified: EfUnidentifiedStore.Map(row)),
            readings, page, cancellationToken);
    }

    private static async Task<IntakeRecordHistory> HistoryAsync<T>(
        IOrderedQueryable<T> events,
        Func<T, IntakeRecordEvent> map,
        IReadOnlyList<ImageVrmSuggestion> readings,
        int page,
        CancellationToken cancellationToken)
    {
        var total = await events.CountAsync(cancellationToken) + readings.Count;
        page = CaseTimelinePage.Clamp(page, total);
        var offset = (page - 1) * CaseTimelinePage.Size;
        // The readings already in the record can displace at most their own
        // count of events. Read just the events that can reach this page.
        var start = Math.Max(0, offset - readings.Count);
        var rows = await events.Skip(start).Take(offset - start + CaseTimelinePage.Size)
            .ToArrayAsync(cancellationToken);
        var items = rows.Select(map)
            .Concat(readings.Select(reading => new IntakeRecordEvent(reading.OccurredAtUtc, Reading: reading)))
            .OrderByDescending(item => item.OccurredAtUtc) // Stable: keep member order at a tie.
            .Skip(offset - start).Take(CaseTimelinePage.Size).ToArray();
        return new(items, total, page);
    }

    private static IQueryable<IntakeRecordNoteEntity> Notes(PegasusDbContext context, IntakeRecord record) =>
        record.ImageIntakeId is { } id
            ? context.IntakeRecordNotes.Where(note => note.ImageIntakeId == id)
            : context.IntakeRecordNotes.Where(note => note.UnidentifiedItemId == record.UnidentifiedItemId);
}

/// <summary>
/// A note or an image preparation locks only its owner. Its state is
/// checked after probing for an exact replay, before any new write.
/// </summary>
internal sealed record LockedIntakeRecord(IntakeRecord Record, string State)
{
    internal static async Task<LockedIntakeRecord> ReadAsync(
        PegasusDbContext context, IntakeRecord record, CancellationToken cancellationToken)
    {
        string state;
        if (record.ImageIntakeId is { } imageId)
        {
            state = await context.ImageIntakes
                .FromSqlInterpolated($"SELECT * FROM [ImageIntakes] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {imageId}")
                .Select(image => image.LifecycleState)
                .SingleOrDefaultAsync(cancellationToken)
                ?? throw new KeyNotFoundException("The Image Intake record does not exist.");
        }
        else
        {
            state = (await EfUnidentifiedStore.LockItemAsync(
                context, record.UnidentifiedItemId!.Value, cancellationToken))?.State
                ?? throw new KeyNotFoundException("The Unidentified item does not exist.");
        }

        return new(record, state);
    }

    internal void RequireOpen()
    {
        if (Record.ImageIntakeId.HasValue)
        {
            ImageIntakeLifecycleRules.RequireTransitionable(EfImageIntakeStore.ParseState(State));
        }
        else
        {
            UnidentifiedValidation.RequireOpen(Enum.Parse<UnidentifiedState>(State));
        }
    }
}
