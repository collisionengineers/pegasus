using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Identity;
using Pegasus.Core.Operations;

namespace Pegasus.Infrastructure.Persistence;

internal sealed class ScheduledMailEntity
{
    public Guid Id { get; set; }
    public Guid CaseId { get; set; }
    public required string ActorSubjectId { get; set; }
    public Guid MailboxId { get; set; }
    public required string OperationKey { get; set; }
    public required string Payload { get; set; }
    public DateTimeOffset DueUtc { get; set; }
    public long Version { get; set; }
    public ScheduledMailState State { get; set; }
    public string? ReasonCode { get; set; }
}

internal sealed class EfScheduledMailStore(IDbContextFactory<PegasusDbContext> factory) : IScheduledMailStore
{
    // Persist the initiating staff identity only. The send engine verifies the
    // enabled account and casework rights again at each provider boundary.
    private sealed class StaffConverter : JsonConverter<ActionActor>
    {
        public override ActionActor Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var staff = JsonSerializer.Deserialize<Sender>(ref reader, options)!;
            return ActionActor.Staff(staff.Id, [staff.Role]);
        }

        public override void Write(Utf8JsonWriter writer, ActionActor value, JsonSerializerOptions options) =>
            JsonSerializer.Serialize(writer, new Sender(Guid.Parse(value.SubjectId), value.Roles.Single()), options);
    }

    private sealed record Sender([property: JsonRequired] Guid Id, [property: JsonRequired] StaffRole Role);
    private static readonly JsonSerializerOptions Options = new() { Converters = { new StaffConverter() } };

    public async Task BookAsync(ScheduledMail item, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginReadCommittedAsync(cancellationToken);
        await EfStaffMailSendStore.AcquireTransactionLockAsync(db, transaction, "staff-mail-prepare", cancellationToken);
        var command = item.Mail;
        var prior = await ForCommand(db, command).SingleOrDefaultAsync(cancellationToken);
        var payload = JsonSerializer.Serialize(item with { Id = Guid.Empty }, Options);
        if (prior is not null && prior.Payload == payload && prior.State == ScheduledMailState.Pending
            && prior.DueUtc == item.DueUtc)
            return;
        if (prior is not null || await db.Set<StaffMailSendOperationEntity>().AnyAsync(row =>
                row.ActorSubjectId == command.Actor.SubjectId && row.MailboxId == command.ApprovedMailboxId
                && row.OperationKey == command.OperationKey, cancellationToken))
            throw new ArgumentException("The send operation has expired. Reload the message and try again.");

        db.Add(new ScheduledMailEntity
        {
            Id = item.Id, CaseId = item.CaseId, DueUtc = item.DueUtc, Version = item.Version,
            State = item.State, ActorSubjectId = command.Actor.SubjectId, MailboxId = command.ApprovedMailboxId,
            OperationKey = command.OperationKey, Payload = payload
        });
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    internal static IQueryable<ScheduledMailEntity> ForCommand(PegasusDbContext db, StaffMailSendCommand command) =>
        db.Set<ScheduledMailEntity>().Where(row => row.ActorSubjectId == command.Actor.SubjectId
            && row.MailboxId == command.ApprovedMailboxId && row.OperationKey == command.OperationKey);

    private static ScheduledMail Read(ScheduledMailEntity row)
    {
        try
        {
            var item = JsonSerializer.Deserialize<ScheduledMail>(row.Payload, Options)
                ?? throw new JsonException("Missing scheduled email.");
            if (item.Mail is null || item.Mail.Actor is null || item.Mail.To is null || item.Mail.Cc is null
                || item.Mail.Attachments is null || item.Mail.Subject is null || item.Mail.Body is null
                || item.CaseId != row.CaseId || item.Mail.Actor.SubjectId != row.ActorSubjectId
                || item.Mail.ApprovedMailboxId != row.MailboxId || item.Mail.OperationKey != row.OperationKey)
                throw new JsonException("Incomplete scheduled email.");
            return item with { Id = row.Id, State = row.State, DueUtc = row.DueUtc, Version = row.Version, ReasonCode = row.ReasonCode };
        }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            var actorId = Guid.TryParse(row.ActorSubjectId, out var parsed) && parsed != Guid.Empty ? parsed : row.Id;
            var mail = new StaffMailSendCommand(ActionActor.Staff(actorId, [StaffRole.User]), row.MailboxId, 0,
                StaffMailPurpose.GeneralCorrespondence, row.CaseId, 0, StaffMailComposeMode.New,
                null, [], [], "", "", [], row.OperationKey);
            var state = row.State is ScheduledMailState.Dispatching or ScheduledMailState.Unknown
                ? row.State : ScheduledMailState.Review;
            return new(row.Id, row.CaseId, 0, row.DueUtc, row.Version, state, mail)
                { Unreadable = true, ReasonCode = ScheduledMailReasons.Unreadable };
        }
    }

    public async Task<IReadOnlyList<ScheduledMail>> ListAsync(Guid caseId, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var rows = await db.Set<ScheduledMailEntity>().AsNoTracking().Where(row => row.CaseId == caseId
            && row.State != ScheduledMailState.Cancelled && row.State != ScheduledMailState.Accepted)
            .Where(row => !db.Set<StaffMailSendOperationEntity>().Any(operation =>
                operation.ActorSubjectId == row.ActorSubjectId && operation.MailboxId == row.MailboxId
                && operation.OperationKey == row.OperationKey
                && (operation.State == StaffMailState.Submitted || operation.State == StaffMailState.Sent)))
            .OrderBy(row => row.DueUtc)
            .Select(row => new
            {
                Row = row,
                From = db.ApprovedMailboxes.Where(mailbox => mailbox.Id == row.MailboxId)
                    .Select(mailbox => mailbox.Address).FirstOrDefault()
            }).ToListAsync(cancellationToken);
        return rows.ConvertAll(entry => Read(entry.Row) with { FromAddress = entry.From });
    }

    public async Task<bool> ChangeAsync(Guid caseId, Guid id, long version, DateTimeOffset? dueUtc,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var state = dueUtc.HasValue ? ScheduledMailState.Pending : ScheduledMailState.Cancelled;
        return await db.Set<ScheduledMailEntity>().Where(row => row.Id == id && row.CaseId == caseId
                && row.Version == version && (row.State == ScheduledMailState.Pending || row.State == ScheduledMailState.Review))
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.State, state)
                .SetProperty(row => row.DueUtc, row => dueUtc ?? row.DueUtc)
                .SetProperty(row => row.ReasonCode, (string?)null)
                .SetProperty(row => row.Version, version + 1), cancellationToken) == 1;
    }

    public async Task<IReadOnlyList<ScheduledMail>> DueAsync(DateTimeOffset now, ScheduledMailCursor? after, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var query = db.Set<ScheduledMailEntity>().AsNoTracking()
            .Where(row => row.State == ScheduledMailState.Pending && row.DueUtc <= now);
        if (after is not null)
            query = query.Where(row => row.DueUtc > after.DueUtc ||
                (row.DueUtc == after.DueUtc && row.Id.CompareTo(after.Id) > 0));
        var rows = await query.OrderBy(row => row.DueUtc).ThenBy(row => row.Id).Take(64).ToListAsync(cancellationToken);
        return rows.ConvertAll(Read);
    }

    public async Task<bool> ClaimAsync(ScheduledMail item, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.Set<ScheduledMailEntity>()
            .Where(row => row.Id == item.Id && row.Version == item.Version && row.State == ScheduledMailState.Pending)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.State, ScheduledMailState.Dispatching)
                .SetProperty(row => row.Version, item.Version + 1), cancellationToken) == 1;
    }

    public async Task<bool> CurrentAsync(Guid caseId, long caseVersion, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.CaseWorkflows.AnyAsync(row => row.CaseId == caseId && row.Version == caseVersion, cancellationToken);
    }

    public async Task FinishAsync(Guid id, long claimedVersion, ScheduledMailState state, string? reasonCode, CancellationToken cancellationToken)
    {
        await SettleAsync(id, claimedVersion, state, reasonCode, cancellationToken);
    }

    public async Task RecoverExpiredAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var candidates = db.Set<ScheduledMailEntity>().AsNoTracking()
            .Where(row => (row.State == ScheduledMailState.Dispatching && row.DueUtc <= now.AddMinutes(-1)) ||
                row.State == ScheduledMailState.Unknown);
        ScheduledMailCursor? cursor = null;
        while (true)
        {
            var page = candidates;
            if (cursor is not null)
                page = page.Where(row => row.DueUtc > cursor.DueUtc ||
                    (row.DueUtc == cursor.DueUtc && row.Id.CompareTo(cursor.Id) > 0));
            var expired = await page.OrderBy(row => row.DueUtc).ThenBy(row => row.Id).Take(64)
                .Select(row => new { row.Id, row.Version, row.DueUtc }).ToListAsync(cancellationToken);
            if (expired.Count == 0) break;
            foreach (var item in expired)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try { await SettleAsync(item.Id, item.Version, ScheduledMailState.Unknown, null, cancellationToken); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception) { /* Leave this claim for a later recovery pass. */ }
            }
            var last = expired[^1];
            cursor = new(last.DueUtc, last.Id);
        }
    }

    private async Task SettleAsync(Guid id, long claimedVersion, ScheduledMailState requested,
        string? reasonCode, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
            if (await TrySettleAsync(id, claimedVersion, requested, reasonCode, cancellationToken)) return;
    }

    private async Task<bool> TrySettleAsync(Guid id, long claimedVersion, ScheduledMailState requested,
        string? reasonCode, CancellationToken cancellationToken)
    {
        await using var probe = await factory.CreateDbContextAsync(cancellationToken);
        var identity = await probe.Set<ScheduledMailEntity>().AsNoTracking()
            .Where(row => row.Id == id && row.Version == claimedVersion &&
                (row.State == ScheduledMailState.Dispatching || row.State == ScheduledMailState.Unknown))
            .Select(row => new { row.ActorSubjectId, row.MailboxId, row.OperationKey }).SingleOrDefaultAsync(cancellationToken);
        if (identity is null) return true;
        var observed = await probe.Set<StaffMailSendOperationEntity>().AsNoTracking()
            .Where(row => row.ActorSubjectId == identity.ActorSubjectId && row.MailboxId == identity.MailboxId
                && row.OperationKey == identity.OperationKey)
            .Select(row => new { row.Id, row.Version }).SingleOrDefaultAsync(cancellationToken);
        IAsyncDisposable? execution = null;
        if (observed is not null)
        {
            try { execution = await new SqlStaffMailExecutionLock(factory).AcquireAsync(observed.Id, cancellationToken); }
            catch (InvalidOperationException) { return true; }
        }
        await using (execution)
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            await using var transaction = await db.Database.BeginReadCommittedAsync(cancellationToken);
            await EfStaffMailSendStore.AcquireTransactionLockAsync(db, transaction, "staff-mail-prepare", cancellationToken);
            var schedule = await db.Set<ScheduledMailEntity>().SingleOrDefaultAsync(row => row.Id == id
                && row.Version == claimedVersion && (row.State == ScheduledMailState.Dispatching || row.State == ScheduledMailState.Unknown)
                && row.ActorSubjectId == identity.ActorSubjectId && row.MailboxId == identity.MailboxId
                && row.OperationKey == identity.OperationKey, cancellationToken);
            if (schedule is null) return true;
            var operation = await db.Set<StaffMailSendOperationEntity>().SingleOrDefaultAsync(row =>
                row.ActorSubjectId == identity.ActorSubjectId && row.MailboxId == identity.MailboxId
                && row.OperationKey == identity.OperationKey, cancellationToken);
            // A journal that appeared after the probe must be retried under its execution lock.
            if (operation?.Id != observed?.Id || operation?.Version != observed?.Version) return false;

            var state = requested;
            var reason = reasonCode;
            if (operation is null)
            {
                state = ScheduledMailState.Review;
                reason ??= ScheduledMailReasons.NotSent;
            }
            else if (operation.State is StaffMailState.Submitted or StaffMailState.Sent)
            {
                state = ScheduledMailState.Accepted;
                reason = null;
            }
            else if (operation.State is StaffMailState.Prepared or StaffMailState.DraftCreating or StaffMailState.DraftReady)
            {
                var before = EfStaffMailSendStore.Map(operation);
                StaffMailStatePolicy.RequireTransition(operation.State, StaffMailState.Failed);
                operation.State = StaffMailState.Failed;
                operation.LastError = "scheduled_send_interrupted";
                operation.Version = checked(operation.Version + 1);
                operation.ConcurrencyToken = Guid.NewGuid();
                db.ActionHistory.Add(EfStaffMailSendStore.History(operation, ActorKind.SystemWorker,
                    "scheduled-mail-recovery", [], "staff-mail-failed", DateTimeOffset.UtcNow,
                    operation.OperationKey, operation.LastError, before, EfStaffMailSendStore.Map(operation)));
                state = ScheduledMailState.Review;
                reason ??= ScheduledMailReasons.NotSent;
            }
            else if (operation.State == StaffMailState.Failed ||
                (operation.State is StaffMailState.Unknown or StaffMailState.Cancelled &&
                 ScheduledMailRecovery.ProvedPreSend(operation.AttemptStage, operation.DraftImmutableId, operation.SubmittedAtUtc)))
            {
                state = ScheduledMailState.Review;
                reason ??= operation.LastError?.StartsWith("graph_rejected_", StringComparison.Ordinal) == true
                    ? ScheduledMailReasons.Refused : ScheduledMailReasons.NotSent;
            }
            else
            {
                state = ScheduledMailState.Unknown;
                reason = null;
            }
            if (schedule.State == state && schedule.ReasonCode == reason) return true;
            schedule.State = state;
            schedule.ReasonCode = reason;
            schedule.Version = checked(schedule.Version + 1);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return true;
        }
    }
}
