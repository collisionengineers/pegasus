using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Operations;

namespace Pegasus.Infrastructure.Persistence;

// Call only while holding staff-mail-prepare. Both booking and preparation
// use the same lock, so neither can cross the other's duplicate check.
internal static class EfScheduledReportGuard
{
    /// <summary>The guard for a booking, whose reports must all be the named Case's.</summary>
    internal static async Task CheckBookingAsync(PegasusDbContext db, StaffMailSendCommand command,
        Guid expectedCaseId, CancellationToken cancellationToken)
    {
        var ids = ReportIds(command);
        var generations = await db.Set<CaseReportGenerationEntity>().AsNoTracking()
            .Where(generation => ids.Contains(generation.Id))
            .Select(generation => new { generation.Id, generation.CaseId }).ToArrayAsync(cancellationToken);
        if (generations.Length != ids.Length || generations.Select(generation => generation.CaseId).Distinct().ToArray() is not [var caseId]
            || expectedCaseId != caseId)
            throw new InvalidOperationException("The report generation is not linked to an exact Case.");
        await CheckAsync(db, command, caseId, booking: true, cancellationToken);
    }

    /// <summary>The guard for a command whose reports are already known to be this Case's.</summary>
    internal static async Task CheckAsync(PegasusDbContext db, StaffMailSendCommand command,
        Guid caseId, bool booking, CancellationToken cancellationToken)
    {
        var ids = ReportIds(command);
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

    private static Guid[] ReportIds(StaffMailSendCommand command) =>
        command.SecondReport is { } second ? [command.ContextId, second.ContextId] : [command.ContextId];
}
