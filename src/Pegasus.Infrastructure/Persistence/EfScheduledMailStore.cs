using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.SqlClient;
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
    public DateTimeOffset? CheckRequestedUtc { get; set; }
    public DateTimeOffset? CheckNotBeforeUtc { get; set; }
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
                HoldReasons = ReadHoldReasons(row.HoldReasonsJson), CanCheckSent = row.State == ScheduledMailState.Unknown };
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
                { Unreadable = true, ReasonCode = ScheduledMailReasons.Unreadable, CanCheckSent = row.State == ScheduledMailState.Unknown };
        }
    }

    private static string[] ReadHoldReasons(string? json)
    {
        try { return json is null ? [] : JsonSerializer.Deserialize<string[]>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    internal static IQueryable<ScheduledMailEntity> OpenRows(PegasusDbContext db) =>
        db.Set<ScheduledMailEntity>().AsNoTracking().Where(row =>
            (row.State == ScheduledMailState.Pending || row.State == ScheduledMailState.Review
                || row.State == ScheduledMailState.Dispatching || row.State == ScheduledMailState.Unknown
                || (row.State == ScheduledMailState.Accepted && db.Set<StaffMailSendOperationEntity>().Any(operation =>
                    operation.ActorSubjectId == row.ActorSubjectId && operation.MailboxId == row.MailboxId
                    && operation.OperationKey == row.OperationKey && operation.State == StaffMailState.Submitted)))
            && !db.Set<StaffMailSendOperationEntity>().Any(operation => operation.ActorSubjectId == row.ActorSubjectId
                && operation.MailboxId == row.MailboxId && operation.OperationKey == row.OperationKey
                && operation.State == StaffMailState.Sent));

    public async Task<ScheduledMailWorkPage> ListWorkAsync(string? search, int page, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var total = await OpenRows(db).CountAsync(cancellationToken);
        if (total == 0)
            return new([], 0, 0, 1);
        page = Math.Min(page, Math.Max(1, (total + ScheduledMailWorkPage.Size - 1) / ScheduledMailWorkPage.Size));
        const string sql = """
            WITH open_rows AS (
              SELECT s.Id, s.CaseId, c.Reference AS CaseReference, s.ActorSubjectId, s.MailboxId,
                     s.OperationKey, s.Payload, s.DueUtc, s.Version, s.State, s.ReasonCode,
                     s.BookingEvidenceJson, s.HoldReasonsJson, COALESCE(u.UserName, s.ActorSubjectId) AS Owner,
                     CASE WHEN ISJSON(s.Payload) = 1 THEN JSON_VALUE(s.Payload, '$.Mail.Subject') ELSE NULL END AS Subject,
                     CAST(CASE WHEN EXISTS (SELECT 1 FROM StaffMailSendOperations o WHERE o.ActorSubjectId = s.ActorSubjectId
                       AND o.MailboxId = s.MailboxId AND o.OperationKey = s.OperationKey AND o.State = N'Submitted') THEN 1 ELSE 0 END AS bit) AS Submitted
              FROM ScheduledMail s JOIN Cases c ON c.Id = s.CaseId
              LEFT JOIN AspNetUsers u ON u.Id = TRY_CONVERT(uniqueidentifier, s.ActorSubjectId)
              WHERE (s.State IN (N'Pending', N'Review', N'Dispatching', N'Unknown') OR
                     (s.State = N'Accepted' AND EXISTS (SELECT 1 FROM StaffMailSendOperations o WHERE o.ActorSubjectId = s.ActorSubjectId
                       AND o.MailboxId = s.MailboxId AND o.OperationKey = s.OperationKey AND o.State = N'Submitted')))
                AND NOT EXISTS (SELECT 1 FROM StaffMailSendOperations o WHERE o.ActorSubjectId = s.ActorSubjectId
                    AND o.MailboxId = s.MailboxId AND o.OperationKey = s.OperationKey AND o.State = N'Sent')
            )
            SELECT *, COUNT(*) OVER() AS FilteredCount FROM open_rows
            WHERE @search IS NULL OR CHARINDEX(@search, CaseReference) > 0 OR CHARINDEX(@search, COALESCE(Subject, N'')) > 0
               OR CHARINDEX(@search, Owner) > 0
            ORDER BY DueUtc, Id OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY
            """;
        async Task<List<ScheduledMailWorkSqlRow>> ReadPageAsync(int selectedPage) => await db.Database.SqlQueryRaw<ScheduledMailWorkSqlRow>(sql,
            new SqlParameter("@search", (object?)search ?? DBNull.Value),
            new SqlParameter("@skip", checked((selectedPage - 1) * ScheduledMailWorkPage.Size)),
            new SqlParameter("@take", ScheduledMailWorkPage.Size)).ToListAsync(cancellationToken);
        var rows = await ReadPageAsync(page);
        if (rows.Count == 0 && page > 1) { page = 1; rows = await ReadPageAsync(page); }
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        var items = rows.Select(row =>
        {
            var entity = new ScheduledMailEntity { Id = row.Id, CaseId = row.CaseId, ActorSubjectId = row.ActorSubjectId,
                MailboxId = row.MailboxId, OperationKey = row.OperationKey, Payload = row.Payload, DueUtc = row.DueUtc,
                Version = row.Version, State = Enum.Parse<ScheduledMailState>(row.State), ReasonCode = row.ReasonCode,
                BookingEvidenceJson = row.BookingEvidenceJson, HoldReasonsJson = row.HoldReasonsJson };
            var item = Read(entity);
            var state = row.Submitted ? ScheduledMailState.Dispatching : item.State == ScheduledMailState.Dispatching
                && now - item.DueUtc >= ScheduledMail.Window ? ScheduledMailState.Unknown : item.State;
            var reasons = item.HoldReasons.ToList();
            if (item.ReasonCode is { } reason) reasons.Insert(0, reason);
            if (state == ScheduledMailState.Unknown) reasons.Add(ScheduledMailReasons.OutcomeUnknown);
            return new ScheduledMailWorkRow(row.CaseId, row.CaseReference, item.Mail.Subject, row.Owner, row.DueUtc, state, reasons);
        }).ToArray();
        return new(items, total, rows.Count == 0 ? 0 : rows[0].FilteredCount, page);
    }

    private sealed class ScheduledMailWorkSqlRow
    {
        public Guid Id { get; init; }
        public Guid CaseId { get; init; }
        public required string CaseReference { get; init; }
        public required string ActorSubjectId { get; init; }
        public Guid MailboxId { get; init; }
        public required string OperationKey { get; init; }
        public required string Payload { get; init; }
        public DateTimeOffset DueUtc { get; init; }
        public long Version { get; init; }
        public required string State { get; init; }
        public string? ReasonCode { get; init; }
        public string? BookingEvidenceJson { get; init; }
        public string? HoldReasonsJson { get; init; }
        public required string Owner { get; init; }
        public string? Subject { get; init; }
        public bool Submitted { get; init; }
        public int FilteredCount { get; init; }
    }

    public async Task<IReadOnlyList<ScheduledMail>> ListAsync(Guid caseId, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var rows = await OpenRows(db).Where(row => row.CaseId == caseId)
            .OrderBy(row => row.DueUtc)
            .Select(row => new
            {
                Row = row,
                Submitted = db.Set<StaffMailSendOperationEntity>().Any(operation =>
                    operation.ActorSubjectId == row.ActorSubjectId && operation.MailboxId == row.MailboxId
                    && operation.OperationKey == row.OperationKey && operation.State == StaffMailState.Submitted),
                From = db.ApprovedMailboxes.Where(mailbox => mailbox.Id == row.MailboxId)
                    .Select(mailbox => mailbox.Address).FirstOrDefault()
            }).ToListAsync(cancellationToken);
        var result = new List<ScheduledMail>(rows.Count);
        foreach (var entry in rows)
        {
            var item = Read(entry.Row) with { FromAddress = entry.From, AwaitingSent = entry.Submitted,
                State = entry.Submitted ? ScheduledMailState.Dispatching : Read(entry.Row).State };
            result.Add(item with { CanReschedule = await CanRescheduleAsync(db, entry.Row, item, cancellationToken) });
        }
        return result;
    }

    public async Task<IReadOnlyList<ScheduledMail>> ListOpenReportsAsync(
        IReadOnlyCollection<Guid> caseIds, CancellationToken cancellationToken)
    {
        if (caseIds.Count == 0) return [];
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var ids = caseIds.Distinct().ToArray();
        var rows = await OpenRows(db).Where(row => ids.Contains(row.CaseId))
            .OrderBy(row => row.CaseId).ThenBy(row => row.DueUtc).ThenBy(row => row.Id)
            .Select(row => new
            {
                Row = row,
                Submitted = db.Set<StaffMailSendOperationEntity>().Any(operation =>
                    operation.ActorSubjectId == row.ActorSubjectId && operation.MailboxId == row.MailboxId
                    && operation.OperationKey == row.OperationKey && operation.State == StaffMailState.Submitted)
            }).ToListAsync(cancellationToken);
        return rows.Select(entry =>
        {
            var item = Read(entry.Row);
            return item.Mail.Purpose != StaffMailPurpose.CaseReport
                ? null
                : item with
                {
                    State = entry.Submitted ? ScheduledMailState.Dispatching : item.State,
                    AwaitingSent = entry.Submitted
                };
        }).Where(item => item is not null).Cast<ScheduledMail>().ToArray();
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
            if (!closed && !held && workflow.Version != item.CaseVersion
                && await ChangedSinceBookingAsync(db, row.CaseId, item.CaseVersion, workflow.Version, cancellationToken))
                reasons.Add(ScheduledMailReasons.Changed);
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
        // A report send's own generated documents go as the delivery rule
        // reads them (CaseReportDeliveryPolicy.IsDeliverable): a version still
        // on its way to Box counts while Pegasus keeps the copy it is filed
        // from. Every other attachment must be filed.
        Guid[] reportGenerations = item.Mail.Purpose == StaffMailPurpose.CaseReport
            ? [.. new[] { item.Report?.GenerationId, item.Second?.GenerationId }.OfType<Guid>()]
            : [];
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
                        && document.CaseId == row.CaseId
                        && (version.CustodyStatus == DocumentCustodyStatus.Confirmed
                            || (version.CustodyStatus == DocumentCustodyStatus.Pending
                                && version.PendingContentStorageKey != null
                                && db.Set<GeneratedCaseArtifactEntity>().Any(artifact =>
                                    reportGenerations.Contains(artifact.GenerationId)
                                    && artifact.VersionId == version.Id)))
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
                // Deliverable as CaseReportDeliveryPolicy.IsDeliverable reads
                // it: a version recorded for the artifact counts whether Box
                // has confirmed it yet or not.
                foreach (var artifact in booked.GeneratedArtifacts)
                    if (!await db.Set<GeneratedCaseArtifactEntity>().AnyAsync(value => value.GenerationId == artifact.GenerationId
                        && value.VersionId == artifact.VersionId
                        && (value.State == nameof(CaseReportArtifactStatus.Confirmed)
                            || value.State == nameof(CaseReportArtifactStatus.Pending)), cancellationToken))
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

    /// <summary>
    /// Whether the steps recorded since the booking hold it as changed
    /// (<see cref="ScheduledMailChanges"/>). Every record of a Case version
    /// step is read. The workflow events and the intake mutation history name
    /// the actor's kind; a staff link that raises a query records the query as
    /// the Worker's and the link as the person's. The Case history names only
    /// a subject. A history row of an operation a typed record already holds
    /// adds nothing. Otherwise it takes the kind of the typed record of the
    /// same step by the same subject (a save's mileage-estimate disposition).
    /// "system" is custody work and the Triage file copy, which write only
    /// there. Any other subject cannot be attributed, so it holds.
    /// </summary>
    private static async Task<bool> ChangedSinceBookingAsync(PegasusDbContext db, Guid caseId, long bookedVersion,
        long currentVersion, CancellationToken cancellationToken)
    {
        var events = await db.CaseWorkflowEvents.AsNoTracking()
            .Where(step => step.CaseId == caseId && step.AfterVersion > bookedVersion
                && step.BeforeVersion < currentVersion && step.AfterVersion > step.BeforeVersion)
            .Select(step => new { step.BeforeVersion, step.AfterVersion, step.ActorKind, step.ActorSubjectId, step.OperationKey })
            .ToListAsync(cancellationToken);
        var intake = await db.IntakeMutationHistory.AsNoTracking()
            .Where(step => step.CaseId == caseId && step.BeforeCaseVersion != null && step.AfterCaseVersion != null
                && step.AfterCaseVersion > bookedVersion && step.BeforeCaseVersion < currentVersion
                && step.AfterCaseVersion > step.BeforeCaseVersion)
            .Select(step => new
            {
                BeforeVersion = step.BeforeCaseVersion!.Value, AfterVersion = step.AfterCaseVersion!.Value, step.ActorKind,
                step.ActorSubjectId, step.OperationKey
            })
            .ToListAsync(cancellationToken);
        var history = await db.CaseHistory.AsNoTracking()
            .Where(step => step.CaseId == caseId && step.BeforeVersion != null && step.AfterVersion > bookedVersion
                && step.BeforeVersion < currentVersion && step.AfterVersion > step.BeforeVersion)
            .Select(step => new { BeforeVersion = step.BeforeVersion!.Value, step.AfterVersion, step.Actor, step.OperationKey })
            .ToListAsync(cancellationToken);
        static ActorKind? KindOf(string value) =>
            Enum.TryParse<ActorKind>(value, out var kind) && Enum.IsDefined(kind) ? kind : null;
        var typed = events.ConvertAll(step => (Step: new CaseVersionStep(step.BeforeVersion, step.AfterVersion,
            KindOf(step.ActorKind), step.OperationKey), Subject: step.ActorSubjectId));
        typed.AddRange(intake.Select(step => (Step: new CaseVersionStep(step.BeforeVersion, step.AfterVersion,
            KindOf(step.ActorKind), step.OperationKey), Subject: step.ActorSubjectId)));
        var steps = typed.ConvertAll(item => item.Step);
        foreach (var row in history)
        {
            if (typed.Exists(item => item.Step.OperationKey == row.OperationKey)) continue;
            var same = typed.Find(item => item.Subject == row.Actor
                && item.Step.BeforeVersion == row.BeforeVersion && item.Step.AfterVersion == row.AfterVersion);
            var kind = same.Subject is not null ? same.Step.Actor
                : row.Actor == "system" ? ActorKind.SystemWorker
                : (ActorKind?)null;
            steps.Add(new CaseVersionStep(row.BeforeVersion, row.AfterVersion, kind, row.OperationKey));
        }
        return ScheduledMailChanges.HoldsBooking(bookedVersion, currentVersion, steps);
    }

    public async Task<IReadOnlyList<string>> HoldReasonsAsync(ScheduledMail item, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var row = await db.Set<ScheduledMailEntity>().AsNoTracking().SingleOrDefaultAsync(value => value.Id == item.Id, cancellationToken);
        return row is null ? [ScheduledMailReasons.Changed] : await EvaluateHoldsAsync(db, row, item, cancellationToken);
    }

    /// <summary>
    /// The booked report is still deliverable as
    /// <see cref="CaseReportDeliveryPolicy.IsDeliverable(CaseReportGenerationRecord)"/>
    /// reads it: the work's current generation, not stale, at the booked
    /// version, whose report is in Box or recorded on its way there.
    /// </summary>
    private static Task<bool> ReportCurrentAsync(PegasusDbContext db, Guid caseId,
        ReportSendReadinessRequest report, CancellationToken cancellationToken)
    {
        var versions = report.Artifacts.Where(artifact => artifact.VersionId.HasValue)
            .Select(artifact => artifact.VersionId!.Value).ToArray();
        return db.Set<CaseReportGenerationEntity>().AnyAsync(generation => generation.Id == report.GenerationId
            && generation.CaseId == caseId && generation.Version == report.ExpectedGenerationVersion
            && generation.State != nameof(CaseReportGenerationState.Stale) && generation.SupersededById == null
            && db.Set<GeneratedCaseArtifactEntity>().Any(artifact => artifact.GenerationId == generation.Id
                && artifact.Kind == nameof(CaseReportArtifactKind.AssessmentReport)
                && (artifact.State == nameof(CaseReportArtifactStatus.Confirmed)
                    || artifact.State == nameof(CaseReportArtifactStatus.Pending))
                && artifact.VersionId != null
                && versions.Contains(artifact.VersionId.Value)), cancellationToken);
    }

    public async Task<bool> RequestCheckAsync(Guid caseId, Guid id, long version, DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginReadCommittedAsync(cancellationToken);
        await EfStaffMailSendStore.AcquireTransactionLockAsync(db, transaction, "staff-mail-prepare", cancellationToken);
        var row = await db.Set<ScheduledMailEntity>().SingleOrDefaultAsync(item => item.Id == id && item.CaseId == caseId
            && item.Version == version && item.State == ScheduledMailState.Unknown, cancellationToken);
        if (row is null) return false;
        if (row.CheckRequestedUtc is null && (row.CheckNotBeforeUtc is null || row.CheckNotBeforeUtc <= nowUtc))
        {
            row.CheckRequestedUtc = nowUtc;
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return true;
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
        // Rescheduling is refused if the Case moves while it is checked; a
        // move before it that does not hold the booking does not refuse it.
        long? caseVersion = null;
        if (dueUtc.HasValue)
        {
            caseVersion = await db.CaseWorkflows.AsNoTracking().Where(work => work.CaseId == caseId)
                .Select(work => (long?)work.Version).SingleOrDefaultAsync(cancellationToken);
            if (caseVersion is null || !await CanRescheduleAsync(db, row, item, cancellationToken)) return false;
        }
        var state = dueUtc.HasValue ? ScheduledMailState.Pending : ScheduledMailState.Cancelled;
        var query = db.Set<ScheduledMailEntity>().Where(row => row.Id == id && row.CaseId == caseId
                && row.Version == version && (row.State == ScheduledMailState.Pending || row.State == ScheduledMailState.Review))
            .AsQueryable();
        if (dueUtc.HasValue)
            query = query.Where(row => db.CaseWorkflows.Any(work => work.CaseId == row.CaseId && work.Version == caseVersion)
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
            if (state != ScheduledMailState.Unknown) schedule.CheckRequestedUtc = null;
            schedule.Version = checked(schedule.Version + 1);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return true;
        }
    }
}
