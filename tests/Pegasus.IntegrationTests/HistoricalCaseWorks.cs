using Microsoft.EntityFrameworkCore;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Seeds a Case on the schema of an earlier migration. The current model writes
/// every CaseWorks column it knows, including ones that schema does not have
/// yet, so the primary work goes in by name with the columns it does have.
/// </summary>
internal static class HistoricalCaseWorks
{
    /// <summary>Saves the added Case and its primary work, on any schema since HistoryCheckPreviousTotalLoss.</summary>
    public static async Task SaveWithPrimaryWorkAsync(
        PegasusDbContext context, Guid caseId, DateTimeOffset createdAtUtc)
    {
        // Tracked as already stored, so the context does not add its own.
        context.CaseWorks.Attach(new CaseWorkEntity
        {
            Id = caseId,
            CaseId = caseId,
            Kind = CaseWorkKinds.Primary,
            CreatedAtUtc = createdAtUtc
        });
        await context.SaveChangesAsync();
        await context.Database.ExecuteSqlAsync($"""
            INSERT INTO CaseWorks (Id, CaseId, Kind, CreatedAtUtc, HistoryCheckPreviousTotalLoss)
            VALUES ({caseId}, {caseId}, {CaseWorkKinds.Primary}, {createdAtUtc}, {false});
            """);
    }
}
