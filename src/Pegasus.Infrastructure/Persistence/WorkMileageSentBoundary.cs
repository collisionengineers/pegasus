using Microsoft.EntityFrameworkCore;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>The sent evidence held for the selected work.</summary>
internal static class WorkMileageSentBoundary
{
    // Lead's interim: an initial report does not close this boundary.
    internal static async Task<bool> HasSentReportAsync(
        PegasusDbContext context, Guid caseId, Guid workId, CancellationToken cancellationToken)
    {
        var pastWorkSent = await context.ActiveCaseWorks.AnyAsync(
            item => item.Id == workId && item.ReportSentEvidenceId != null, cancellationToken);
        if (pastWorkSent || await context.CaseDeclaredReportSends.AnyAsync(
                item => item.WorkId == workId && item.UndoneAtUtc == null,
                cancellationToken))
        {
            return true;
        }

        return workId == await CaseWorkScope.CurrentIdAsync(context, caseId, cancellationToken)
            && await context.CaseWorkflows.AnyAsync(
                item => item.CaseId == caseId && item.ReportSentEvidenceId != null, cancellationToken);
    }
}
