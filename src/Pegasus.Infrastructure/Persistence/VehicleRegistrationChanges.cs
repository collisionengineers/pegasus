using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.AiWork;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// A registration change clears what described the previous vehicle and keeps
/// what was valued for it as history. Its mark is one of the Case's
/// action-history rows, whose event says which work changed. A valuation or
/// applied calculation made at or before the work's latest mark is the previous
/// vehicle's: no reader takes it as current. An Audit inherits the marks its
/// Inspection had when the Audit was created.
/// </summary>
internal static class VehicleRegistrationChanges
{
    private const string AggregateType = "case";
    private const string PrimaryEvent = "vehicle_registration_changed";
    private const string AuditEvent = "audit_vehicle_registration_changed";

    // What a kept market research record that names a registration is marked
    // with: whether that was the work's vehicle as it arrived. The read looks
    // for the mark's own text, as KeptRecord writes it: a card read never
    // parses a record, which need not be readable.
    private const string ResearchedVehicleMember = "researchedVehicle";
    private const string WorksVehicle = "works";
    private const string AnotherVehicle = "another";
    private const string WorksVehicleMark = "\"" + ResearchedVehicleMember + "\":\"" + WorksVehicle + "\"";
    private const string AnotherVehicleMark = "\"" + ResearchedVehicleMember + "\":\"" + AnotherVehicle + "\"";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Marks the change. <paramref name="now"/> is the instant the same save
    /// blanks the guide cards at, so a card it blanked is not current.
    /// </summary>
    public static void Record(
        PegasusDbContext context,
        Guid caseId,
        Guid workId,
        ActionActor actor,
        string operationKey,
        string? previous,
        string? current,
        DateTimeOffset now) =>
        context.ActionHistory.Add(new()
        {
            Id = Guid.NewGuid(),
            AggregateType = AggregateType,
            AggregateId = caseId.ToString("D"),
            EventKind = workId == caseId ? PrimaryEvent : AuditEvent,
            ActorKind = actor.Kind.ToString(),
            ActorSubjectId = actor.SubjectId,
            ActorRolesJson = EfVehicleWorkflowStore.RolesJson(actor),
            OccurredAtUtc = now,
            Outcome = "Succeeded",
            CorrelationId = operationKey,
            BeforeJson = JsonSerializer.Serialize(new { Registration = previous }, JsonOptions),
            AfterJson = JsonSerializer.Serialize(new { Registration = current }, JsonOptions),
            PolicyVersion = $"{Pegasus.Core.Cases.CaseWorkspacePolicy.PolicyKey}/v{Pegasus.Core.Cases.CaseWorkspacePolicy.PolicyVersion}"
        });

    /// <summary>
    /// Marks an Undo that leaves the Case with another vehicle than the Audit
    /// held, as the Audit's last change. The registrations themselves are
    /// compared: recording a first one leaves no mark to go by.
    /// </summary>
    public static async Task RecordUndoAsync(
        PegasusDbContext context,
        Guid caseId,
        Guid auditWorkId,
        ActionActor actor,
        string operationKey,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var fields = await context.CaseDataFields.AsNoTracking()
            .Where(field => (field.WorkId == caseId || field.WorkId == auditWorkId)
                && field.FieldName == CaseDataFieldNames.VehicleRegistration)
            .Select(field => new { field.WorkId, field.ValueKind, field.Value })
            .ToListAsync(cancellationToken);
        var audits = Held(auditWorkId);
        var inspections = Held(caseId);
        if (audits != inspections)
        {
            Record(context, caseId, auditWorkId, actor, operationKey, audits, inspections, now);
        }

        string? Held(Guid workId) => EfVehicleWorkflowStore.CurrentRegistration(
            fields.Where(field => field.WorkId == workId).Select(field => (field.ValueKind, field.Value)));
    }

    /// <summary>The Case's marks, one for each save or Undo that changed its registration.</summary>
    public static IQueryable<ActionHistoryEntity> Records(PegasusDbContext context, Guid caseId)
    {
        var aggregateId = caseId.ToString("D");
        return context.ActionHistory.Where(item => item.AggregateType == AggregateType
            && item.AggregateId == aggregateId
            && (item.EventKind == PrimaryEvent || item.EventKind == AuditEvent));
    }

    /// <summary>
    /// Whether the work's registration changed at or after <paramref name="since"/>,
    /// so a card written by then has been blanked.
    /// </summary>
    public static Task<bool> ChangedSinceAsync(
        PegasusDbContext context,
        Guid workId,
        DateTimeOffset since,
        CancellationToken cancellationToken) =>
        Marks(context).AnyAsync(
            change => change.WorkId == workId && change.OccurredAtUtc >= since, cancellationToken);

    /// <summary>
    /// Whether research is another vehicle's than the work's, which is so only
    /// on a Case whose registration has changed: it names a registration the
    /// work does not, or, naming none, answers a request begun (taken, else
    /// asked) before the latest change or for an undone Audit's vehicle.
    /// Its card is written beside the current one, never over it.
    /// </summary>
    public static async Task<bool> IsForAnotherVehicleAsync(
        PegasusDbContext context,
        Guid workId,
        string? registration,
        DateTimeOffset? begunAtUtc,
        CancellationToken cancellationToken)
    {
        if (!NamesAVehicle(registration))
        {
            return begunAtUtc is { } begun
                && (await ChangedSinceAsync(context, workId, begun, cancellationToken)
                    || await UndoneVehicles(context).AnyAsync(
                        undone => undone.WorkId == workId && undone.FromUtc <= begun && begun <= undone.ToUtc,
                        cancellationToken));
        }

        return await CaseMarks(context).AnyAsync(change => change.WorkId == workId, cancellationToken)
            && !await ValuationRegistrationGuard.MatchesAsync(context, workId, registration!, cancellationToken);
    }

    /// <summary>
    /// The record a submission keeps: as sent, and where it names a
    /// registration, marked with what <see cref="IsForAnotherVehicleAsync"/>
    /// answered. Readers take that answer and compare no registrations again.
    /// </summary>
    public static string KeptRecord(string recordJson, string? registration, bool anotherVehicle)
    {
        if (!NamesAVehicle(registration))
        {
            return recordJson;
        }

        var record = JsonNode.Parse(recordJson)!.AsObject();
        record[ResearchedVehicleMember] = anotherVehicle ? AnotherVehicle : WorksVehicle;
        return record.ToJsonString(JsonOptions);
    }

    private static bool NamesAVehicle(string? registration) =>
        ImageIntakeLifecycleRules.NormalizeRegistrationInput(registration).Length > 0;

    /// <summary>
    /// Those of <paramref name="jobs"/> that nobody held across the latest
    /// registration change of the Case's current work, or took for an undone
    /// Audit's vehicle. A research request taken then is being done for the
    /// previous vehicle: it is no longer the Case's pending one. One still
    /// waiting, a lapsed taking included, is.
    /// </summary>
    public static IQueryable<AiJobEntity> NotTakenBeforeTheLastChange(
        PegasusDbContext context,
        IQueryable<AiJobEntity> jobs,
        Guid caseId,
        DateTimeOffset now)
    {
        var works = CaseWorkScope.SelectedIds(context, caseId, CaseWorkSelector.Current);
        var changes = Marks(context);
        var undoneVehicles = UndoneVehicles(context);
        var taken = nameof(AiJobState.Taken);
        return jobs.Where(job => !(job.State == taken
            && job.LeaseExpiresAtUtc > now
            && (changes.Any(change => works.Contains(change.WorkId) && change.OccurredAtUtc >= job.TakenAtUtc)
                || undoneVehicles.Any(undone => works.Contains(undone.WorkId)
                    && undone.FromUtc <= job.TakenAtUtc && job.TakenAtUtc <= undone.ToUtc))));
    }

    /// <summary>
    /// The valuation cards that are the current vehicle's. A card counts from
    /// when it was last written. AI research belongs to the vehicle it was done
    /// for, since research begun on the previous vehicle can land after the
    /// change: an AI job's counts from when it was taken, unless that was for an
    /// undone Audit's vehicle, and a submission from Pegasus Desktop naming
    /// a registration only where that was the work's vehicle as it arrived. A
    /// Case with no mark is filtered no further.
    /// </summary>
    public static IQueryable<CaseValuationEntity> CurrentValuations(
        PegasusDbContext context,
        IQueryable<CaseValuationEntity> valuations)
    {
        var changes = Marks(context);
        var caseChanges = CaseMarks(context);
        var undoneVehicles = UndoneVehicles(context);
        var research = nameof(ValuationSource.AiMarketResearch);
        return valuations.Where(item =>
            !caseChanges.Any(change => change.WorkId == item.WorkId)
            || (item.Source != research
                && !changes.Any(change => change.WorkId == item.WorkId
                    && change.OccurredAtUtc >= (item.LastEditedAtUtc ?? item.RecordedAtUtc)))
            || (item.Source == research
                && (context.AiJobs.Any(job => job.MarketResearchValuationId == item.Id
                        && !changes.Any(change => change.WorkId == item.WorkId
                            && change.OccurredAtUtc >= (job.TakenAtUtc ?? job.CreatedAtUtc))
                        && !undoneVehicles.Any(undone => undone.WorkId == item.WorkId
                            && undone.FromUtc <= (job.TakenAtUtc ?? job.CreatedAtUtc)
                            && (job.TakenAtUtc ?? job.CreatedAtUtc) <= undone.ToUtc))
                    // A submission naming the work's vehicle counts from when it
                    // arrived; one naming another never does.
                    || context.MarketResearchSubmissions.Any(submission => submission.ValuationId == item.Id
                        && submission.RecordJson.Contains(WorksVehicleMark)
                        && !changes.Any(change => change.WorkId == item.WorkId
                            && change.OccurredAtUtc >= submission.SubmittedAtUtc))
                    // One naming none counts from when the job it answered was
                    // taken (else asked), and with no job, when it arrived.
                    || context.MarketResearchSubmissions.Any(submission => submission.ValuationId == item.Id
                        && !submission.RecordJson.Contains(WorksVehicleMark)
                        && !submission.RecordJson.Contains(AnotherVehicleMark)
                        && !changes.Any(change => change.WorkId == item.WorkId
                            && change.OccurredAtUtc >= (context.AiJobs
                                .Where(job => job.JobId == submission.ClosedAiJobId)
                                .Select(job => (DateTimeOffset?)(job.TakenAtUtc ?? job.CreatedAtUtc))
                                .FirstOrDefault() ?? submission.SubmittedAtUtc))
                        && !context.AiJobs.Any(job => job.JobId == submission.ClosedAiJobId
                            && undoneVehicles.Any(undone => undone.WorkId == item.WorkId
                                && undone.FromUtc <= (job.TakenAtUtc ?? job.CreatedAtUtc)
                                && (job.TakenAtUtc ?? job.CreatedAtUtc) <= undone.ToUtc)))
                    // A card with no request of its own, such as an Audit's
                    // copy, counts from when it was written.
                    || (!context.AiJobs.Any(job => job.MarketResearchValuationId == item.Id)
                        && !context.MarketResearchSubmissions.Any(submission => submission.ValuationId == item.Id)
                        && !changes.Any(change => change.WorkId == item.WorkId
                            && change.OccurredAtUtc >= (item.LastEditedAtUtc ?? item.RecordedAtUtc))))));
    }

    /// <summary>The applied calculations that are the current vehicle's.</summary>
    public static IQueryable<AppliedValuationSnapshotEntity> CurrentSnapshots(
        PegasusDbContext context,
        IQueryable<AppliedValuationSnapshotEntity> snapshots)
    {
        var changes = Marks(context);
        return snapshots.Where(item => !changes.Any(change =>
            change.WorkId == item.WorkId && change.OccurredAtUtc >= item.AcceptedAtUtc));
    }

    // The index on aggregate type, id and time serves this: one seek per work.
    private static IQueryable<Mark> Marks(PegasusDbContext context) =>
        from work in context.CaseWorks
        from change in context.ActionHistory
        where change.AggregateType == AggregateType
            // SQL writes the identifier in capitals where the row holds it in
            // small letters: the column's collation ignores case.
            && change.AggregateId == work.CaseId.ToString()
            && ((work.Id == work.CaseId && change.EventKind == PrimaryEvent)
                // An Audit made after an undone one starts without its marks.
                || (work.Id != work.CaseId
                    && change.EventKind == AuditEvent
                    && change.OccurredAtUtc >= work.CreatedAtUtc)
                // An Audit starts from its Inspection's marks as they then
                // stood; the Inspection's later ones are its own.
                || (work.Id != work.CaseId
                    && change.EventKind == PrimaryEvent
                    && change.OccurredAtUtc <= work.CreatedAtUtc))
        select new Mark { WorkId = work.Id, OccurredAtUtc = change.OccurredAtUtc };

    /// <summary>Every mark of the work's Case, whichever of its works changed.</summary>
    private static IQueryable<Mark> CaseMarks(PegasusDbContext context) =>
        from work in context.CaseWorks
        from change in context.ActionHistory
        where change.AggregateType == AggregateType
            && change.AggregateId == work.CaseId.ToString()
            && (change.EventKind == PrimaryEvent || change.EventKind == AuditEvent)
        select new Mark { WorkId = work.Id, OccurredAtUtc = change.OccurredAtUtc };

    /// <summary>
    /// When research was begun for an undone Audit's vehicle: from the Audit's
    /// start to each of its marks, the Undo's own among them. The Case's other
    /// works hold none of those marks.
    /// </summary>
    private static IQueryable<UndoneVehicle> UndoneVehicles(PegasusDbContext context) =>
        from audit in context.CaseWorks
        from work in context.CaseWorks
        from change in context.ActionHistory
        where audit.Kind == CaseWorkKinds.Audit
            && audit.UndoneAtUtc != null
            && work.CaseId == audit.CaseId
            && work.Id != audit.Id
            && change.AggregateType == AggregateType
            && change.AggregateId == audit.CaseId.ToString()
            && change.EventKind == AuditEvent
            && change.OccurredAtUtc >= audit.CreatedAtUtc
            && change.OccurredAtUtc <= audit.UndoneAtUtc
        select new UndoneVehicle
        {
            WorkId = work.Id,
            FromUtc = audit.CreatedAtUtc,
            ToUtc = change.OccurredAtUtc
        };

    private sealed class Mark
    {
        public Guid WorkId { get; init; }
        public DateTimeOffset OccurredAtUtc { get; init; }
    }

    private sealed class UndoneVehicle
    {
        public Guid WorkId { get; init; }
        public DateTimeOffset FromUtc { get; init; }
        public DateTimeOffset ToUtc { get; init; }
    }
}
