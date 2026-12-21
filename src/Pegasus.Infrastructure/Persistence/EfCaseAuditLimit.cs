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
    /// The rule for the third-party insurer an Inspection's
    /// <paramref name="workId"/> records, or for the Claim Source any Case's
    /// names, or null when neither withholds Audit reports. CE's outcome is
    /// read only when the Claim Source setting turns on it.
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
        if (caseType == CaseType.Inspection
            && CaseAuditLimit.ForThirdPartyInsurer(thirdPartyInsurer) is { } insurerLimit)
        {
            return insurerLimit;
        }
        if (!Guid.TryParse(claimSource, out var claimSourceId))
        {
            return null;
        }

        var source = await context.Organizations.AsNoTracking()
            .Where(item => item.Id == claimSourceId && item.Role == "claim_source")
            .Select(item => new { item.Name, item.AuditReports })
            .FirstOrDefaultAsync(cancellationToken);
        if (source is null || source.AuditReports == ClaimSourceAuditReportsPolicy.AllowCode)
        {
            return null;
        }

        var setting = ClaimSourceAuditReportsPolicy.Parse(source.AuditReports);
        var totalLoss = setting == ClaimSourceAuditReports.NotOnTotalLoss
            && await context.CaseAssessmentFields.AsNoTracking()
                .AnyAsync(
                    field => field.WorkId == workId
                        && field.FieldPath == AssessmentVocabulary.Outcome
                        && field.Value == TotalLossOutcome,
                    cancellationToken);
        return new(source.Name, setting, totalLoss);
    }
}
