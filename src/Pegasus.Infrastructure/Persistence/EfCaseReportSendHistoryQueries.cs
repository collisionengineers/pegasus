using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Operations;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// What a Case's report has already been sent (v28 P23): the sends that
/// actually left the approved mailbox, counted from the staff-send operations
/// that carried one of this work's generations (either report of a send that
/// carried both), with the report date of the one sent last, when it was
/// sent (Outlook's Sent time, else when it was observed in the Sent folder)
/// and the addresses it went to, To and Cc apart (v41 K5); a report-sent mark
/// later than every e-mail is the one sent last, at its marked time. A
/// prepared-but-unsent delivery is not a send. Only the Next action's
/// accepted count starts again on Return to Engineer. A mark stands
/// until staff remove it. A send of an initial report is counted in
/// neither: it shows only in the Case's history and correspondence.
/// </summary>
internal sealed class EfCaseReportSendHistoryQueries(
    IDbContextFactory<PegasusDbContext> contextFactory) : ICaseReportSendHistoryQueries
{
    private static readonly JsonSerializerOptions SnapshotJsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions RecipientsJsonOptions = new() { PropertyNameCaseInsensitive = true };

    private sealed record SentRecipients(
        IReadOnlyList<StaffMailRecipient> To,
        IReadOnlyList<StaffMailRecipient> Cc);

    /// <summary>Whether any version of the work's report has been sent or may have left.</summary>
    internal static Task<bool> AnySendAsync(
        PegasusDbContext context, Guid caseId, Guid workId, CancellationToken cancellationToken) =>
        AnySendQuery(context, caseId, workId).SingleAsync(cancellationToken);

    private static IQueryable<bool> AnySendQuery(PegasusDbContext context, Guid caseId, Guid workId)
    {
        var aggregateId = caseId.ToString("D");
        return context.CaseWorks.AsNoTracking().Where(work => work.Id == workId && work.CaseId == caseId)
            .Select(work => work.ReportSentEvidenceId != null
                || context.CaseDeclaredReportSends.Any(item => item.WorkId == workId && item.UndoneAtUtc == null)
                || context.CaseWorkflows.Any(item => item.CaseId == caseId && item.ReportSentEvidenceId != null
                    && (work.Kind == CaseWorkKinds.Audit || !context.ActiveCaseWorks.Any(audit =>
                        audit.CaseId == caseId && audit.Kind == CaseWorkKinds.Audit)))
                || (workId == caseId && context.ActionHistory.Any(item => item.AggregateType == "case"
                    && item.AggregateId == aggregateId && item.EventKind == EfCaseWorkflowStore.ReturnedToEngineerEvent
                    && !context.CaseWorks.Any(audit => audit.CaseId == caseId && audit.Kind == CaseWorkKinds.Audit
                        && audit.CreatedAtUtc <= item.OccurredAtUtc
                        && (audit.UndoneAtUtc == null || audit.UndoneAtUtc > item.OccurredAtUtc))
                    && item.BeforeJson != null && SqlJson.Value(item.BeforeJson, "$.ReportSentEvidenceId") != null))
                || context.Set<StaffMailSendOperationEntity>().Any(send => send.Purpose == StaffMailPurpose.CaseReport
                    && (send.State == StaffMailState.Sending || send.State == StaffMailState.Submitted
                        || send.State == StaffMailState.Sent || send.State == StaffMailState.Unknown)
                    && context.Set<CaseReportGenerationEntity>().Any(generation => generation.WorkId == workId
                        && (generation.Id == send.ContextId || generation.Id == send.SecondContextId))));

    }

    public async Task<RecordedReportSend?> FindCallerReplayAsync(
        ActionActor actor, Guid caseId, string operationKey, string callerRequestHash,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var recorded = await context.Set<StaffMailSendOperationEntity>().AsNoTracking()
            .Where(send => send.ActorSubjectId == actor.SubjectId && send.OperationKey == operationKey
                && send.CallerRequestHash != null)
            .Select(send => new
            {
                Send = send,
                Report = context.Set<CaseReportGenerationEntity>()
                    .Where(generation => generation.Id == send.ContextId)
                    .Select(generation => new { generation.CaseId, generation.Work.Kind })
                    .FirstOrDefault()
            })
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (recorded is null)
        {
            return null;
        }

        var sent = recorded.Send;
        if (recorded.Report is not { } report
            || report.CaseId != caseId
            || !string.Equals(sent.OperationKey, operationKey, StringComparison.Ordinal)
            || !CaseOperationReplay.FixedTimeEquals(sent.CallerRequestHash!, callerRequestHash))
        {
            throw new CaseOperationConflictException(caseId, operationKey);
        }

        var attachments = JsonSerializer.Deserialize<StaffMailAttachment[]>(sent.AttachmentsJson) ?? [];
        return new(
            EfStaffMailSendStore.Map(sent) with
            {
                AttachmentFileNames = [.. attachments.Select(attachment => attachment.FileName)]
            },
            report.Kind == CaseWorkKinds.Audit ? CaseWorkKind.Audit : CaseWorkKind.Primary,
            sent.SecondContextId);
    }

    public async Task<CaseReportSendHistory> GetAsync(Guid caseId, CaseWorkSelector work, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        // Only sends of the named work's reports count: an Audit report's
        // re-send suffix never counts the Inspection's sends, nor the other
        // way round (decision X).
        var workId = await CaseWorkScope.ResolveIdAsync(context, caseId, work, cancellationToken)
            .ConfigureAwait(false);
        var sentCheck = AnySendQuery(context, caseId, workId);
        var facts = await context.CaseWorks.AsNoTracking().Where(item => item.Id == workId)
            .Select(item => new
            {
                AnySend = sentCheck.Single(),
                Declaration = (from declaration in context.CaseDeclaredReportSends.AsNoTracking()
                    join generation in context.Set<CaseReportGenerationEntity>().AsNoTracking()
                        on new { declaration.GenerationId, declaration.WorkId }
                        equals new { GenerationId = generation.Id, generation.WorkId }
                    where declaration.WorkId == workId && declaration.UndoneAtUtc == null && !generation.IsInitial
                    orderby declaration.MarkedAtUtc descending, declaration.Id
                    select new { declaration.MarkedAtUtc, generation.SnapshotJson }).FirstOrDefault()
            }).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (facts is null) return CaseReportSendHistory.None;
        var anySend = facts.AnySend;
        var declaration = facts.Declaration;
        var accepted =
            from send in context.Set<StaffMailSendOperationEntity>().AsNoTracking()
            from generation in context.Set<CaseReportGenerationEntity>().AsNoTracking()
            where (generation.Id == send.ContextId || generation.Id == send.SecondContextId)
                && generation.WorkId == workId
                && !generation.IsInitial
                && send.Purpose == StaffMailPurpose.CaseReport
                && (send.State == StaffMailState.Submitted || send.State == StaffMailState.Sent)
            // An e-mail's time is Outlook's Sent time, else when Pegasus first
            // observed it, as every report-send reader takes it (ReportSends).
            select new
            {
                send.State,
                AcceptedAtUtc = send.SubmittedAtUtc ?? send.ProviderSentAtUtc ?? send.ObservedSentAtUtc,
                SentAtUtc = send.ProviderSentAtUtc ?? send.ObservedSentAtUtc,
                send.RecipientsJson,
                generation.SnapshotJson
            };
        // Return acts on the work that was current at the time. While an
        // Audit stands its returns leave the first report's sends alone.
        var returns = context.CaseWorkflowEvents.Where(item => item.CaseId == caseId
            && item.EventType == EfCaseWorkflowStore.ReturnedToEngineerEvent);
        if (workId == caseId)
        {
            returns = returns.Where(item => !context.CaseWorks.Any(audit => audit.CaseId == caseId
                && audit.Kind == CaseWorkKinds.Audit && audit.CreatedAtUtc <= item.OccurredAtUtc
                && (audit.UndoneAtUtc == null || audit.UndoneAtUtc > item.OccurredAtUtc)));
        }
        // Read the cutoff with the handful of sends, in the same statement.
        var states = await accepted.Select(row => new
        {
            row.State,
            row.AcceptedAtUtc,
            ReturnedAtUtc = returns.OrderByDescending(item => item.AfterVersion)
                .Select(item => (DateTimeOffset?)item.OccurredAtUtc).FirstOrDefault()
        }).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (states.Count == 0 && declaration is null)
        {
            return CaseReportSendHistory.None with { AnySend = anySend };
        }

        var marked = declaration is null ? 0 : 1;
        var acceptedCount = states.Count(row =>
            CaseReportSendHistory.CountsForNextAction(row.AcceptedAtUtc, row.ReturnedAtUtc)) + marked;
        var sentCount = states.Count(row => row.State == StaffMailState.Sent) + marked;
        if (states.All(row => row.State != StaffMailState.Sent))
        {
            var snapshot = declaration is null
                ? null
                : JsonSerializer.Deserialize<CaseReportGenerationSnapshot>(declaration.SnapshotJson, SnapshotJsonOptions);
            return new CaseReportSendHistory(sentCount, snapshot?.ReportDate, acceptedCount, declaration?.MarkedAtUtc)
                { AnySend = anySend };
        }

        var sent = accepted.Where(row => row.State == StaffMailState.Sent);

        // Only the newest send is read in full: the counts, its report date,
        // when it was sent and who it went to are all the history carries.
        // A mark later than it is the latest send, with no recipients.
        var newest = await sent
            .OrderByDescending(row => row.SentAtUtc)
            .Select(row => new { row.SnapshotJson, row.SentAtUtc, row.RecipientsJson })
            .FirstAsync(cancellationToken)
            .ConfigureAwait(false);
        var latest = JsonSerializer.Deserialize<CaseReportGenerationSnapshot>(
            newest.SnapshotJson, SnapshotJsonOptions);
        var recipients = JsonSerializer.Deserialize<SentRecipients>(newest.RecipientsJson, RecipientsJsonOptions);
        var markedLater = declaration is not null && declaration.MarkedAtUtc > newest.SentAtUtc;
        var declarationSnapshot = markedLater
            ? JsonSerializer.Deserialize<CaseReportGenerationSnapshot>(declaration!.SnapshotJson, SnapshotJsonOptions)
            : null;
        return new CaseReportSendHistory(
            sentCount,
            markedLater ? declarationSnapshot?.ReportDate : latest?.ReportDate,
            acceptedCount,
            markedLater ? declaration!.MarkedAtUtc : newest.SentAtUtc,
            markedLater ? null : [.. (recipients?.To ?? []).Select(recipient => recipient.Address)],
            markedLater ? null : [.. (recipients?.Cc ?? []).Select(recipient => recipient.Address)])
            { AnySend = anySend };
    }

    /// <summary>
    /// How many of the work's reports were observed sent, the count the
    /// re-send name follows: a report frozen after one is filed under its
    /// Re-send name. An initial report's sends are not counted, so the
    /// report after it takes its first-send name.
    /// </summary>
    internal static Task<int> SentCountAsync(PegasusDbContext context, Guid workId, CancellationToken cancellationToken)
    {
        var observed =
            from send in context.Set<StaffMailSendOperationEntity>().AsNoTracking()
            join generation in context.Set<CaseReportGenerationEntity>().AsNoTracking() on send.ContextId equals generation.Id
            where generation.WorkId == workId && !generation.IsInitial
                && send.Purpose == StaffMailPurpose.CaseReport && send.State == StaffMailState.Sent
            select (Guid?)send.Id;
        var observedSecond =
            from send in context.Set<StaffMailSendOperationEntity>().AsNoTracking()
            join generation in context.Set<CaseReportGenerationEntity>().AsNoTracking() on send.SecondContextId equals (Guid?)generation.Id
            where generation.WorkId == workId && !generation.IsInitial
                && send.Purpose == StaffMailPurpose.CaseReport && send.State == StaffMailState.Sent
            select (Guid?)send.Id;
        var declared =
            from declaration in context.CaseDeclaredReportSends.AsNoTracking()
            join generation in context.Set<CaseReportGenerationEntity>().AsNoTracking()
                on new { declaration.GenerationId, declaration.WorkId }
                equals new { GenerationId = generation.Id, generation.WorkId }
            where declaration.WorkId == workId
                && declaration.UndoneAtUtc == null
                && !generation.IsInitial
            select (Guid?)declaration.Id;
        return observed.Concat(observedSecond).Concat(declared).CountAsync(cancellationToken);
    }

    /// <summary>
    /// The current work's workflow evidence is checked by the caller. A
    /// standing mark, Sent e-mail or an operation that could still send
    /// either attachment also prevents Undo, even before a poll links it.
    /// </summary>
    internal static Task<bool> SentOrSendingAsync(
        PegasusDbContext context, Guid workId, CancellationToken cancellationToken) =>
        context.Set<CaseReportGenerationEntity>().AsNoTracking()
            .AnyAsync(generation => generation.WorkId == workId
                && (context.CaseDeclaredReportSends.Any(mark => mark.WorkId == workId
                    && mark.GenerationId == generation.Id && mark.UndoneAtUtc == null)
                    || context.Set<StaffMailSendOperationEntity>().Any(mail =>
                        mail.Purpose == StaffMailPurpose.CaseReport
                        && mail.State != StaffMailState.Cancelled && mail.State != StaffMailState.Failed
                        && (mail.ContextId == generation.Id || mail.SecondContextId == generation.Id))),
                cancellationToken);

    internal static async Task<bool> InitialAndRealReportSentAsync(
        PegasusDbContext context, Guid caseId, CancellationToken cancellationToken)
    {
        var kinds = await (from send in context.Set<StaffMailSendOperationEntity>().AsNoTracking()
            from generation in context.Set<CaseReportGenerationEntity>().AsNoTracking()
            where (generation.Id == send.ContextId || generation.Id == send.SecondContextId)
                && generation.WorkId == caseId
                && send.Purpose == StaffMailPurpose.CaseReport
                && (send.State == StaffMailState.Submitted || send.State == StaffMailState.Sent)
            select generation.IsInitial).Distinct().ToListAsync(cancellationToken);
        if (!kinds.Contains(true))
        {
            return false;
        }

        // A real report counts as sent when it was e-mailed or when its send
        // is recorded by a current report-sent mark; an initial report cannot
        // be marked, so its send is always an e-mail.
        return kinds.Contains(false) || await (
            from declaration in context.CaseDeclaredReportSends.AsNoTracking()
            join generation in context.Set<CaseReportGenerationEntity>().AsNoTracking()
                on new { declaration.GenerationId, declaration.WorkId }
                equals new { GenerationId = generation.Id, generation.WorkId }
            where generation.CaseId == caseId
                && declaration.UndoneAtUtc == null
                && !generation.IsInitial
            select declaration.Id).AnyAsync(cancellationToken);
    }
}
