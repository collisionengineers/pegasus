using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Identity;
using Pegasus.Core.Documents;
using Pegasus.Core.Operations;
using Pegasus.Core.Reports;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Workflow;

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
    public string? BookingEvidenceJson { get; set; }
    public string? HoldReasonsJson { get; set; }
    public DateTimeOffset? BookedAtUtc { get; set; }
    public string? TidyEligibilityJson { get; set; }
}

internal sealed class EfScheduledMailStore(IDbContextFactory<PegasusDbContext> factory, TimeProvider? timeProvider = null) : IScheduledMailStore
{
    private static readonly string[] AuthorizedRoleNames = ["USER", "ENGINEER", "ADMINISTRATOR"];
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
        if (command.Purpose == StaffMailPurpose.CaseReport)
            await EfScheduledReportGuard.CheckAsync(db, command, item.CaseId, true, cancellationToken);

        var evidence = await EfScheduledMailEvidence.CaptureAsync(db, item, cancellationToken);
        var bookedAt = (timeProvider ?? TimeProvider.System).GetUtcNow();
        ScheduledTidyEligibility? tidy = null;
        if (command.TidiesCaseCorrespondence)
            tidy = new(await EfSentCaseCorrespondenceTidyStore.ListMessagesAsync(db, item.CaseId, bookedAt, cancellationToken),
                await EfSentCaseCorrespondenceTidyStore.ListUnretainedForwardOriginalsAsync(db, item.CaseId, bookedAt, cancellationToken));
        db.Add(new ScheduledMailEntity
        {
            Id = item.Id, CaseId = item.CaseId, DueUtc = item.DueUtc, Version = item.Version,
            State = item.State, ActorSubjectId = command.Actor.SubjectId, MailboxId = command.ApprovedMailboxId,
            OperationKey = command.OperationKey, Payload = payload,
            BookingEvidenceJson = JsonSerializer.Serialize(evidence), BookedAtUtc = bookedAt,
            TidyEligibilityJson = tidy is null ? null : JsonSerializer.Serialize(tidy)
        });
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    internal static IQueryable<ScheduledMailEntity> ForCommand(PegasusDbContext db, StaffMailSendCommand command) =>
        db.Set<ScheduledMailEntity>().Where(row => row.ActorSubjectId == command.Actor.SubjectId
            && row.MailboxId == command.ApprovedMailboxId && row.OperationKey == command.OperationKey);

    internal static ScheduledMail Read(ScheduledMailEntity row)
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
            return item with { Id = row.Id, State = row.State, DueUtc = row.DueUtc, Version = row.Version,
                ReasonCode = row.ReasonCode, BookingEvidenceJson = row.BookingEvidenceJson,
                HoldReasons = ReadHoldReasons(row.HoldReasonsJson) };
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

    private static IReadOnlyList<string> ReadHoldReasons(string? json)
    {
        try { return json is null ? [] : JsonSerializer.Deserialize<string[]>(json) ?? []; }
        catch (JsonException) { return []; }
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
        var result = new List<ScheduledMail>(rows.Count);
        foreach (var entry in rows)
        {
            var item = Read(entry.Row) with { FromAddress = entry.From };
            result.Add(item with { CanReschedule = await CanRescheduleAsync(db, entry.Row, item, cancellationToken) });
        }
        return result;
    }

    private static async Task<bool> CanRescheduleAsync(PegasusDbContext db, ScheduledMailEntity row,
        ScheduledMail item, CancellationToken cancellationToken)
    {
        if (item.Unreadable || row.State is not (ScheduledMailState.Pending or ScheduledMailState.Review)
            || await db.Set<StaffMailSendOperationEntity>().AnyAsync(operation => operation.ActorSubjectId == row.ActorSubjectId
                && operation.MailboxId == row.MailboxId && operation.OperationKey == row.OperationKey, cancellationToken))
            return false;
        return (await EvaluateHoldsAsync(db, row, item, cancellationToken)).Count == 0;
    }

    private static async Task<IReadOnlyList<string>> EvaluateHoldsAsync(PegasusDbContext db, ScheduledMailEntity row,
        ScheduledMail item, CancellationToken cancellationToken)
    {
        var reasons = new List<string>();
        var workflow = await db.CaseWorkflows.AsNoTracking().SingleOrDefaultAsync(work => work.CaseId == row.CaseId, cancellationToken);
        if (workflow is null || !Enum.TryParse<CaseLifecycleState>(workflow.State, out var lifecycle))
            reasons.Add(ScheduledMailReasons.Changed);
        else
        {
            var closed = CaseLifecycleRules.IsTerminal(lifecycle) || workflow.ArchivedAtUtc is not null;
            var held = lifecycle == CaseLifecycleState.Held || workflow.HeldAtUtc is not null;
            if (closed) reasons.Add(ScheduledMailReasons.Closed);
            if (held) reasons.Add(ScheduledMailReasons.Held);
            if (!closed && !held && workflow.Version != item.CaseVersion) reasons.Add(ScheduledMailReasons.Changed);
        }
        if (!Guid.TryParse(row.ActorSubjectId, out var staffId) || staffId == Guid.Empty ||
            !await db.Users.AsNoTracking().Where(user => user.Id == staffId && user.IsEnabled)
                .AnyAsync(user => db.UserRoles.Where(role => role.UserId == user.Id)
                    .Join(db.Roles, role => role.RoleId, role => role.Id, (_, role) => role.NormalizedName)
                    .Any(roleName => AuthorizedRoleNames.Contains(roleName!)), cancellationToken))
            reasons.Add(ScheduledMailReasons.Staff);
        if (!await db.ApprovedMailboxes.AnyAsync(mailbox => mailbox.Id == row.MailboxId && mailbox.AllowOutgoing
            && mailbox.ActivatedAtUtc != null && mailbox.MailboxIdentity != null && mailbox.SentFolderIdentity != null
            && mailbox.MailboxGeneration == item.Mail.ExpectedMailboxGeneration, cancellationToken))
            reasons.Add(ScheduledMailReasons.Mailbox);
        if ((item.Report is { } report && !await ReportCurrentAsync(db, row.CaseId, report, cancellationToken)) ||
            (item.Second is { } second && !await ReportCurrentAsync(db, row.CaseId, second, cancellationToken)))
            reasons.Add(ScheduledMailReasons.Report);
        if (item.Mail.OriginalMessage is { } original && !await db.Set<RetainedMailboxMessageEntity>().AnyAsync(message =>
            message.Id == original.RetainedMessageId && message.MailboxId == original.ApprovedMailboxId
            && message.ImmutableMessageId == original.ImmutableMessageId
            && message.InternetMessageIdentity == original.InternetMessageId
            && message.ConversationIdentity == original.ConversationId, cancellationToken))
            reasons.Add(ScheduledMailReasons.Original);
        foreach (var attachment in item.Mail.Attachments)
        {
            var available = attachment.IntakeAssetId is { } assetId
                ? await db.IntakeAssets.AnyAsync(asset => asset.Id == assetId
                    && asset.IntakeReceiptId == attachment.IntakeReceiptId && asset.CustodyStatus == "confirmed"
                    && asset.BoxFileId != null && asset.BoxVersionId != null && asset.BoxParentFolderId != null
                    && asset.ContentHash == attachment.Sha256 && asset.ContentLength == attachment.ContentLength, cancellationToken)
                : await (from version in db.Set<DocumentVersionEntity>()
                    join document in db.Set<CaseDocumentEntity>() on version.DocumentId equals document.Id
                    where version.Id == attachment.VersionId && document.Id == attachment.DocumentId
                        && document.CaseId == row.CaseId && version.CustodyStatus == DocumentCustodyStatus.Confirmed
                        && !version.IsLogicallyRemoved && version.Sha256 == attachment.Sha256
                        && version.ContentLength == attachment.ContentLength
                    select version.Id).AnyAsync(cancellationToken);
            if (!available) { reasons.Add(ScheduledMailReasons.Attachments); break; }
        }
        try
        {
            var booked = row.BookingEvidenceJson is null ? null : JsonSerializer.Deserialize<ScheduledBookingEvidence>(row.BookingEvidenceJson);
            if (booked is null || booked.Rules is null || booked.Recipients is null || booked.GeneratedArtifacts is null)
            {
                if (!reasons.Contains(ScheduledMailReasons.Closed) && !reasons.Contains(ScheduledMailReasons.Held)
                    && !reasons.Contains(ScheduledMailReasons.Changed)) reasons.Add(ScheduledMailReasons.Changed);
            }
            else
            {
                var current = await EfScheduledMailEvidence.CaptureAsync(db, item, cancellationToken);
                if (!string.Equals(booked.Rules, current.Rules, StringComparison.Ordinal)) reasons.Add(ScheduledMailReasons.Rules);
                if (!(reasons.Contains(ScheduledMailReasons.Original) && item.Mail.Purpose != StaffMailPurpose.CaseReport)
                    && booked.Recipients.Any(recipient => !current.Recipients.Contains(recipient)))
                    reasons.Add(ScheduledMailReasons.Recipients);
                foreach (var artifact in booked.GeneratedArtifacts)
                    if (!await db.Set<GeneratedCaseArtifactEntity>().AnyAsync(value => value.GenerationId == artifact.GenerationId
                        && value.VersionId == artifact.VersionId && value.State == nameof(CaseReportArtifactStatus.Confirmed), cancellationToken))
                    {
                        if (!reasons.Contains(ScheduledMailReasons.Report)) reasons.Add(ScheduledMailReasons.Report);
                        break;
                    }
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException or InvalidDataException or NotSupportedException)
        {
            if (!reasons.Contains(ScheduledMailReasons.Closed) && !reasons.Contains(ScheduledMailReasons.Held)
                && !reasons.Contains(ScheduledMailReasons.Changed)) reasons.Add(ScheduledMailReasons.Changed);
        }
        return reasons;
    }

    public async Task<IReadOnlyList<string>> HoldReasonsAsync(ScheduledMail item, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var row = await db.Set<ScheduledMailEntity>().AsNoTracking().SingleOrDefaultAsync(value => value.Id == item.Id, cancellationToken);
        return row is null ? [ScheduledMailReasons.Changed] : await EvaluateHoldsAsync(db, row, item, cancellationToken);
    }

    private static Task<bool> ReportCurrentAsync(PegasusDbContext db, Guid caseId,
        ReportSendReadinessRequest report, CancellationToken cancellationToken)
    {
        var versions = report.Artifacts.Where(artifact => artifact.VersionId.HasValue)
            .Select(artifact => artifact.VersionId!.Value).ToArray();
        return db.Set<CaseReportGenerationEntity>().AnyAsync(generation => generation.Id == report.GenerationId
            && generation.CaseId == caseId && generation.Version == report.ExpectedGenerationVersion
            && generation.State == nameof(CaseReportGenerationState.Confirmed) && generation.SupersededById == null
            && db.Set<GeneratedCaseArtifactEntity>().Any(artifact => artifact.GenerationId == generation.Id
                && artifact.Kind == nameof(CaseReportArtifactKind.AssessmentReport)
                && artifact.State == nameof(CaseReportArtifactStatus.Confirmed) && artifact.VersionId != null
                && versions.Contains(artifact.VersionId.Value)), cancellationToken);
    }

    public async Task<bool> ChangeAsync(Guid caseId, Guid id, long version, DateTimeOffset? dueUtc,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginReadCommittedAsync(cancellationToken);
        await EfStaffMailSendStore.AcquireTransactionLockAsync(db, transaction, "staff-mail-prepare", cancellationToken);
        var row = await db.Set<ScheduledMailEntity>().AsNoTracking().SingleOrDefaultAsync(value => value.Id == id
            && value.CaseId == caseId && value.Version == version
            && (value.State == ScheduledMailState.Pending || value.State == ScheduledMailState.Review), cancellationToken);
        if (row is null) return false;
        var item = Read(row);
        if (dueUtc.HasValue && !await CanRescheduleAsync(db, row, item, cancellationToken))
            return false;
        var state = dueUtc.HasValue ? ScheduledMailState.Pending : ScheduledMailState.Cancelled;
        var query = db.Set<ScheduledMailEntity>().Where(row => row.Id == id && row.CaseId == caseId
                && row.Version == version && (row.State == ScheduledMailState.Pending || row.State == ScheduledMailState.Review))
            .AsQueryable();
        if (dueUtc.HasValue)
            query = query.Where(row => db.CaseWorkflows.Any(work => work.CaseId == row.CaseId && work.Version == item.CaseVersion)
                && !db.Set<StaffMailSendOperationEntity>().Any(operation => operation.ActorSubjectId == row.ActorSubjectId
                    && operation.MailboxId == row.MailboxId && operation.OperationKey == row.OperationKey));
        var changed = await query
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.State, state)
                .SetProperty(row => row.DueUtc, row => dueUtc ?? row.DueUtc)
                .SetProperty(row => row.ReasonCode, (string?)null)
                .SetProperty(row => row.HoldReasonsJson, (string?)null)
                .SetProperty(row => row.Version, version + 1), cancellationToken) == 1;
        await transaction.CommitAsync(cancellationToken);
        return changed;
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

    public async Task FinishAsync(Guid id, long claimedVersion, ScheduledMailState state, string? reasonCode,
        IReadOnlyList<string> holdReasons, CancellationToken cancellationToken)
    {
        await SettleAsync(id, claimedVersion, state, reasonCode, holdReasons, cancellationToken);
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
                try { await SettleAsync(item.Id, item.Version, ScheduledMailState.Unknown, null, [], cancellationToken); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception) { /* Leave this claim for a later recovery pass. */ }
            }
            var last = expired[^1];
            cursor = new(last.DueUtc, last.Id);
        }
    }

    private async Task SettleAsync(Guid id, long claimedVersion, ScheduledMailState requested,
        string? reasonCode, IReadOnlyList<string> holdReasons, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
            if (await TrySettleAsync(id, claimedVersion, requested, reasonCode, holdReasons, cancellationToken)) return;
    }

    private async Task<bool> TrySettleAsync(Guid id, long claimedVersion, ScheduledMailState requested,
        string? reasonCode, IReadOnlyList<string> holdReasons, CancellationToken cancellationToken)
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
                if (holdReasons.Count == 0) reason ??= ScheduledMailReasons.NotSent;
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
                if (holdReasons.Count == 0) reason ??= operation.LastError?.StartsWith("graph_rejected_", StringComparison.Ordinal) == true
                    ? ScheduledMailReasons.Refused : ScheduledMailReasons.NotSent;
            }
            else
            {
                state = ScheduledMailState.Unknown;
                reason = null;
            }
            var reasonsJson = state == ScheduledMailState.Review && holdReasons.Count > 0
                ? JsonSerializer.Serialize(holdReasons) : null;
            if (schedule.State == state && schedule.ReasonCode == reason && schedule.HoldReasonsJson == reasonsJson) return true;
            schedule.State = state;
            schedule.ReasonCode = reason;
            schedule.HoldReasonsJson = reasonsJson;
            schedule.Version = checked(schedule.Version + 1);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return true;
        }
    }
}
