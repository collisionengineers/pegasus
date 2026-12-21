using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Assessment;
using Pegasus.Core.Identity;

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
        string previous,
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

    /// <summary>The Case's marks, one for each save that changed a registration.</summary>
    public static IQueryable<ActionHistoryEntity> Records(PegasusDbContext context, Guid caseId)
    {
        var aggregateId = caseId.ToString("D");
        return context.ActionHistory.Where(item => item.AggregateType == AggregateType
            && item.AggregateId == aggregateId
            && (item.EventKind == PrimaryEvent || item.EventKind == AuditEvent));
    }

    /// <summary>
    /// The valuation cards that are the current vehicle's. A card counts from
    /// when it was last written. AI research counts from when it was asked
    /// for, since research asked for the previous vehicle can land after the
    /// change. A work with no mark is filtered no further.
    /// </summary>
    public static IQueryable<CaseValuationEntity> CurrentValuations(
        PegasusDbContext context,
        IQueryable<CaseValuationEntity> valuations)
    {
        var changes = Marks(context);
        var research = nameof(ValuationSource.AiMarketResearch);
        return valuations.Where(item =>
            !changes.Any(change => change.WorkId == item.WorkId)
            || (item.Source != research
                && !changes.Any(change => change.WorkId == item.WorkId
                    && change.OccurredAtUtc >= (item.LastEditedAtUtc ?? item.RecordedAtUtc)))
            || (item.Source == research
                && (context.AiJobs.Any(job => job.MarketResearchValuationId == item.Id
                        && !changes.Any(change => change.WorkId == item.WorkId
                            && change.OccurredAtUtc >= job.CreatedAtUtc))
                    // A submission from Pegasus Desktop was asked for when the
                    // job it answered was, and with no job, when it arrived.
                    || context.MarketResearchSubmissions.Any(submission => submission.ValuationId == item.Id
                        && !changes.Any(change => change.WorkId == item.WorkId
                            && change.OccurredAtUtc >= (context.AiJobs
                                .Where(job => job.JobId == submission.ClosedAiJobId)
                                .Select(job => (DateTimeOffset?)job.CreatedAtUtc)
                                .FirstOrDefault() ?? submission.SubmittedAtUtc)))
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

    private sealed class Mark
    {
        public Guid WorkId { get; init; }
        public DateTimeOffset OccurredAtUtc { get; init; }
    }
}
