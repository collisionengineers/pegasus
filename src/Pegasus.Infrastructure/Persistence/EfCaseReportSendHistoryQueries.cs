using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Operations;
using Pegasus.Core.Cases;
using Pegasus.Core.Reports;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// What a Case's report has already been sent (v28 P23): the sends that
/// actually left the approved mailbox, counted from the staff-send operations
/// that carried one of this work's generations (either report of a send that
/// carried both), with the report date of the one sent last, when it was
/// sent (Outlook's Sent time, else when it was observed in the Sent folder)
/// and the addresses it went to, To and Cc apart (v41 K5); a report-sent mark
/// later than every e-mail is the one sent last, at its marked time. A
/// prepared-but-unsent delivery is not a send. The accepted count also counts
/// the sends Graph accepted whose Sent item is not yet observed: the Next
/// action follows it rather than waiting for the Sent poll (operator, 12
/// October 2026), while the re-send suffix keeps to observed sends, so a
/// replayed send keeps its name. A send of an initial report is counted in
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

    public async Task<CaseReportSendHistory> GetAsync(Guid caseId, CaseWorkSelector work, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        // Only sends of the named work's reports count: an Audit report's
        // re-send suffix never counts the Inspection's sends, nor the other
        // way round (decision X).
        var workId = await CaseWorkScope.ResolveIdAsync(context, caseId, work, cancellationToken)
            .ConfigureAwait(false);
        var declaration = await (
                from item in context.CaseDeclaredReportSends.AsNoTracking()
                join generation in context.Set<CaseReportGenerationEntity>().AsNoTracking()
                    on new { item.GenerationId, item.WorkId }
                    equals new { GenerationId = generation.Id, generation.WorkId }
                where item.WorkId == workId && item.UndoneAtUtc == null && !generation.IsInitial
                orderby item.MarkedAtUtc descending, item.Id
                select new { item.MarkedAtUtc, generation.SnapshotJson })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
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
                SentAtUtc = send.ProviderSentAtUtc ?? send.ObservedSentAtUtc,
                send.RecipientsJson,
                generation.SnapshotJson
            };
        // One statement gives both counts: a work has a handful of sends, so
        // their states are read and counted here.
        var states = await accepted.Select(row => row.State).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (states.Count == 0 && declaration is null)
        {
            return CaseReportSendHistory.None;
        }

        var acceptedCount = states.Count + (declaration is null ? 0 : 1);
        var sentCount = states.Count(state => state == StaffMailState.Sent) + (declaration is null ? 0 : 1);
        if (states.All(state => state != StaffMailState.Sent))
        {
            var snapshot = declaration is null
                ? null
                : JsonSerializer.Deserialize<CaseReportGenerationSnapshot>(declaration.SnapshotJson, SnapshotJsonOptions);
            return new(sentCount, snapshot?.ReportDate, acceptedCount, declaration?.MarkedAtUtc);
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
        return new(
            sentCount,
            markedLater ? declarationSnapshot?.ReportDate : latest?.ReportDate,
            acceptedCount,
            markedLater ? declaration!.MarkedAtUtc : newest.SentAtUtc,
            markedLater ? null : [.. (recipients?.To ?? []).Select(recipient => recipient.Address)],
            markedLater ? null : [.. (recipients?.Cc ?? []).Select(recipient => recipient.Address)]);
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
         from generation in context.Set<CaseReportGenerationEntity>().AsNoTracking()
         where (generation.Id == send.ContextId || generation.Id == send.SecondContextId)
             && generation.WorkId == workId
             && !generation.IsInitial
             && send.Purpose == StaffMailPurpose.CaseReport
             && send.State == StaffMailState.Sent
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
        return observed.Concat(declared).CountAsync(cancellationToken);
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
                && generation.CaseId == caseId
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
