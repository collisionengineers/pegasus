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
        // Operation replay above always probes the writer's own record.
        // Only the read combines notes from the item's journey.
        var notes = Notes(context, record).Select(note => new
        {
            note.Id, note.OccurredAtUtc, note.ActorSubjectId, note.ActorKind, note.Note, note.ViaConnector,
            UnidentifiedItemId = (Guid?)null, UnidentifiedReference = (string?)null
        });
        if (record.ImageIntakeId is { } imageId)
        {
            notes = notes.Concat(
                from source in OriginalItems(context, context.ImageIntakes.Where(image => image.Id == imageId))
                join note in context.IntakeRecordNotes on (Guid?)source.ItemId equals note.UnidentifiedItemId
                select new
                {
                    note.Id, note.OccurredAtUtc, note.ActorSubjectId, note.ActorKind, note.Note, note.ViaConnector,
                    note.UnidentifiedItemId, UnidentifiedReference = (string?)source.Reference
                });
        }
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
                ViaConnector = note.ViaConnector,
                UnidentifiedItemId = note.UnidentifiedItemId,
                UnidentifiedReference = note.UnidentifiedReference
            })
            .ToArrayAsync(cancellationToken);
        return new(entries, total, page);
    }

    private sealed class OriginalItem
    {
        public Guid? CaseId { get; init; }
        public Guid ItemId { get; init; }
        public required string Reference { get; init; }
    }

    // Register images preserves the origin. A group can later resolve to
    // the Case instead of the image record, so follow that stable key even
    // when the current resolution has changed.
    private static IQueryable<OriginalItem> OriginalItems(
        PegasusDbContext context, IQueryable<ImageIntakeEntity> images)
    {
        // A group can adopt a registration originally made for its first
        // receipt. Adoption preserves that receipt and its earlier notes.
        var origins = images.Select(image => new
            {
                image.MergedIntoCaseId, OriginKind = nameof(UnidentifiedOriginKind.Receipt), OriginId = image.OriginReceiptId
            })
            .Concat(images.Where(image => image.SubmissionGroupId != null).Select(image => new
            {
                image.MergedIntoCaseId, OriginKind = nameof(UnidentifiedOriginKind.SubmissionGroup),
                OriginId = image.SubmissionGroupId!.Value
            }));
        return from origin in origins
               join item in context.UnidentifiedItems on new { origin.OriginKind, origin.OriginId }
                   equals new { item.OriginKind, item.OriginId }
               select new OriginalItem { CaseId = origin.MergedIntoCaseId, ItemId = item.Id, Reference = item.Reference };
    }

    internal sealed class CaseRecordNote
    {
        public Guid CaseId { get; init; }
        public required IntakeRecordNoteEntity Note { get; init; }
        public required string Reference { get; init; }
    }

    /// <summary>One source for the Case list figure and the Case's paged Notes.</summary>
    internal static IQueryable<CaseRecordNote> OnCases(PegasusDbContext context, IQueryable<Guid> caseIds)
    {
        var merged = context.ImageIntakes.Where(image => image.MergedIntoCaseId != null
            && caseIds.Contains(image.MergedIntoCaseId.Value));
        var inherited = OriginalItems(context, merged)
            .Select(item => new { CaseId = item.CaseId!.Value, item.ItemId, item.Reference });

        // Start at the Case's current links so the direct path can seek by
        // receipt and (OriginKind, OriginId). A group names one destination
        // only once its members agree. Its several receipts still give one
        // item, including when it can also be reached through a merge.
        var receipts = CurrentIntakeAssociations.LinksTo(context, caseIds);
        var origins = receipts.Select(link => new
            {
                link.CaseId, OriginKind = nameof(UnidentifiedOriginKind.Receipt), OriginId = link.IntakeReceiptId
            })
            .Concat(
                from link in receipts
                join work in context.IntakeWorkItems on (Guid?)link.IntakeReceiptId equals work.ProcessedReceiptId
                join member in context.IntakeSubmissionGroupMembers on work.StagedReceiptId equals member.StagedReceiptId
                select new { link.CaseId, OriginKind = nameof(UnidentifiedOriginKind.SubmissionGroup), OriginId = member.GroupId });
        var direct =
            from origin in origins
            join item in context.UnidentifiedItems on new { origin.OriginKind, origin.OriginId }
                equals new { item.OriginKind, item.OriginId }
            where item.ResolutionTargetKind == nameof(UnidentifiedResolutionTargetKind.InstructionCase)
                && item.ResolutionTargetId == origin.CaseId.ToString().Replace("-", string.Empty)
            select new { origin.CaseId, ItemId = item.Id, item.Reference };

        var images =
            from image in merged
            join note in context.IntakeRecordNotes on (Guid?)image.Id equals note.ImageIntakeId
            select new CaseRecordNote { CaseId = image.MergedIntoCaseId!.Value, Note = note, Reference = image.ImageIntakeReference };
        var items =
            from source in inherited.Union(direct)
            join note in context.IntakeRecordNotes on (Guid?)source.ItemId equals note.UnidentifiedItemId
            select new CaseRecordNote { CaseId = source.CaseId, Note = note, Reference = source.Reference };
        return images.Concat(items);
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
