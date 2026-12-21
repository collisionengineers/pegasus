using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Operations;

namespace Pegasus.Infrastructure.Persistence;

// Call only while holding staff-mail-prepare. Both booking and preparation
// use the same lock, so neither can cross the other's duplicate check.
internal static class EfScheduledReportGuard
{
    internal static async Task CheckAsync(PegasusDbContext db, StaffMailSendCommand command,
        Guid? expectedCaseId, bool booking, CancellationToken cancellationToken)
    {
        var ids = command.SecondReport is { } second
            ? new[] { command.ContextId, second.ContextId }
            : [command.ContextId];
        var generations = await db.Set<CaseReportGenerationEntity>().AsNoTracking()
            .Where(generation => ids.Contains(generation.Id))
            .Select(generation => new { generation.Id, generation.CaseId }).ToArrayAsync(cancellationToken);
        if (generations.Length != ids.Length || generations.Select(generation => generation.CaseId).Distinct().ToArray() is not [var caseId]
            || (expectedCaseId is { } namedCase && namedCase != caseId))
            throw new InvalidOperationException("The report generation is not linked to an exact Case.");

        var open = await db.Set<ScheduledMailEntity>().AsNoTracking().Where(row => row.CaseId == caseId
            && row.Id != command.ScheduleId && (row.State == ScheduledMailState.Pending || row.State == ScheduledMailState.Dispatching
                || row.State == ScheduledMailState.Review || row.State == ScheduledMailState.Unknown))
            .Select(row => new
            {
                Row = row,
                Sent = db.Set<StaffMailSendOperationEntity>().Any(operation => operation.ActorSubjectId == row.ActorSubjectId
                    && operation.MailboxId == row.MailboxId && operation.OperationKey == row.OperationKey && operation.State == StaffMailState.Sent),
                Submitted = db.Set<StaffMailSendOperationEntity>().Any(operation => operation.ActorSubjectId == row.ActorSubjectId
                    && operation.MailboxId == row.MailboxId && operation.OperationKey == row.OperationKey && operation.State == StaffMailState.Submitted)
            }).Where(entry => !entry.Sent).ToListAsync(cancellationToken);
        var matches = new List<(ScheduledMailState State, bool Submitted)>();
        foreach (var entry in open)
        {
            var row = entry.Row;
            var other = EfScheduledMailStore.Read(row);
            if (other.Unreadable || (other.Mail.Purpose == StaffMailPurpose.CaseReport) != (other.Report is not null)
                || (other.Report is { } report && (report.CaseId != row.CaseId || report.GenerationId != other.Mail.ContextId))
                || ((other.Second is null) != (other.Mail.SecondReport is null))
                || (other.Second is { } secondReport && (secondReport.CaseId != row.CaseId
                    || secondReport.GenerationId != other.Mail.SecondReport!.ContextId)))
                throw new ScheduledReportConflictException(ScheduledReportConflictException.Unreadable);
            if (other.Mail.Purpose == StaffMailPurpose.CaseReport &&
                (ids.Contains(other.Mail.ContextId) || other.Mail.SecondReport is { } otherSecond && ids.Contains(otherSecond.ContextId)))
                matches.Add((row.State, entry.Submitted));
        }
        if (matches.Any(row => row.Submitted || row.State == ScheduledMailState.Dispatching))
            throw new ScheduledReportConflictException(ScheduledReportConflictException.Sending);
        if (matches.Any(row => row.State == ScheduledMailState.Unknown))
            throw new ScheduledReportConflictException(ScheduledReportConflictException.Unknown);
        if (matches.Count > 0)
            throw new ScheduledReportConflictException(ScheduledReportConflictException.Booked);

        if (booking && await db.Set<StaffMailSendOperationEntity>().AsNoTracking().AnyAsync(operation =>
            operation.Purpose == StaffMailPurpose.CaseReport
            && (operation.State == StaffMailState.Prepared || operation.State == StaffMailState.DraftCreating
                || operation.State == StaffMailState.DraftReady || operation.State == StaffMailState.Sending
                || operation.State == StaffMailState.Submitted)
            && (ids.Contains(operation.ContextId) || (operation.SecondContextId != null && ids.Contains(operation.SecondContextId.Value))),
            cancellationToken))
            throw new ScheduledReportConflictException(ScheduledReportConflictException.Sending);
    }
}
