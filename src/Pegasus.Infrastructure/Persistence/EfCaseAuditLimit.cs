using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Lifecycle;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The audit limit of the primary work, read live: Create audit asks it
/// inside its transaction and the Case page and Cases list ask it with the
/// frame, so all three use the latest facts and Claim Source setting.
/// </summary>
internal static class EfCaseAuditLimit
{
    private const string TotalLossOutcome = "total_loss";

    /// <summary>
    /// The rule of the third-party insurer an Inspection's
    /// <paramref name="workId"/> records where it withholds the Audit, else of
    /// the Claim Source any Case's names, or null when that one allows every
    /// Audit. CE's outcome is read only when a setting turns on it.
    /// </summary>
    public static async Task<CaseAuditLimit?> ReadAsync(
        PegasusDbContext context, Guid workId, CancellationToken cancellationToken)
    {
        var insurers = EfCaseDataStore.ThirdPartyInsurerFields(context);
        var claimSources = EfCaseDataStore.ClaimSourceFields(context);
        var recorded = await context.CaseWorks.AsNoTracking()
            .Where(work => work.Id == workId)
            .Select(work => new
            {
                work.Case.Type,
                Insurer = insurers.Where(field => field.WorkId == work.Id)
                    .Select(field => field.Value).FirstOrDefault(),
                ClaimSource = claimSources.Where(field => field.WorkId == work.Id)
                    .Select(field => field.Value).FirstOrDefault()
            })
            .SingleAsync(cancellationToken);
        return await ForAsync(
            context, workId, CaseTypeCodes.Parse(recorded.Type), recorded.Insurer, recorded.ClaimSource, cancellationToken);
    }

    /// <summary>The same rule for a caller that read the two fields with its own statement.</summary>
    public static async Task<CaseAuditLimit?> ForAsync(
        PegasusDbContext context,
        Guid workId,
        CaseType caseType,
        string? thirdPartyInsurer,
        string? claimSource,
        CancellationToken cancellationToken)
    {
        if (caseType == CaseType.Inspection && thirdPartyInsurer is not null)
        {
            var setting = await context.ThirdPartyInsurers.AsNoTracking()
                .Where(item => item.Name == thirdPartyInsurer)
                .Select(item => item.AuditReports)
                .SingleAsync(cancellationToken);
            if (await LimitAsync(context, workId, thirdPartyInsurer, setting, cancellationToken)
                is { Withholds: true } insurerLimit)
            {
                return insurerLimit;
            }
        }
        if (!Guid.TryParse(claimSource, out var claimSourceId))
        {
            return null;
        }

        var source = await context.Organizations.AsNoTracking()
            .Where(item => item.Id == claimSourceId && item.Role == "claim_source")
            .Select(item => new { item.Name, item.AuditReports })
            .FirstOrDefaultAsync(cancellationToken);
        return source is null
            ? null
            : await LimitAsync(context, workId, source.Name, source.AuditReports, cancellationToken);
    }

    private static async Task<CaseAuditLimit?> LimitAsync(
        PegasusDbContext context, Guid workId, string name, string auditReports, CancellationToken cancellationToken)
    {
        var setting = ClaimSourceAuditReportsPolicy.Parse(auditReports);
        if (setting == ClaimSourceAuditReports.Allow)
        {
            return null;
        }

        var totalLoss = setting == ClaimSourceAuditReports.NotOnTotalLoss
            && await context.CaseAssessmentFields.AsNoTracking()
                .AnyAsync(
                    field => field.WorkId == workId
                        && field.FieldPath == AssessmentVocabulary.Outcome
                        && field.Value == TotalLossOutcome,
                    cancellationToken);
        return new(name, setting, totalLoss);
    }
}
