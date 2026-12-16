using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Lifecycle;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The audit limit of an Inspection + Audit Case, read live: Create audit asks
/// it inside its transaction and the Case page and Cases list ask it with the
/// frame, so all three use the latest facts and Claim Source setting.
/// </summary>
internal static class EfCaseAuditLimit
{
    private const string TotalLossOutcome = "total_loss";

    /// <summary>
    /// The rule for the Case's third-party insurer, or the Claim Source the
    /// Case's <paramref name="workId"/> names, or null when neither withholds
    /// Audit reports. The Inspection's outcome is read only when the Claim
    /// Source setting turns on it.
    /// </summary>
    public static async Task<CaseAuditLimit?> ReadAsync(
        PegasusDbContext context, Guid workId, CancellationToken cancellationToken)
    {
        var fields = await context.CaseDataFields.AsNoTracking()
            .Where(field => field.WorkId == workId
                && (field.FieldName == CaseDataFieldNames.ThirdPartyInsurer
                    || field.FieldName == CaseDataFieldNames.ClaimSourceId)
                && (field.ValueKind == CaseDataCodes.Confirmed || field.ValueKind == CaseDataCodes.Fact)
                && (field.FieldName == CaseDataFieldNames.ClaimSourceId
                    || field.Value != CaseDataFieldValues.ClearedValue))
            .Select(field => new { field.FieldName, field.ValueKind, field.Value })
            .ToListAsync(cancellationToken);

        var thirdPartyInsurer = fields
            .Where(field => field.FieldName == CaseDataFieldNames.ThirdPartyInsurer)
            .OrderBy(field => field.ValueKind == CaseDataCodes.Confirmed ? 0 : 1)
            .Select(field => field.Value)
            .FirstOrDefault();
        if (CaseAuditLimit.ForThirdPartyInsurer(thirdPartyInsurer) is { } thirdPartyLimit)
        {
            return thirdPartyLimit;
        }

        // Keep the cleared confirmed row: its empty value prevents the fill's
        // Claim Source fact from becoming active again.
        var recorded = fields
            .Where(field => field.FieldName == CaseDataFieldNames.ClaimSourceId)
            .OrderBy(field => field.ValueKind == CaseDataCodes.Confirmed ? 0 : 1)
            .Select(field => field.Value)
            .FirstOrDefault();
        if (!Guid.TryParse(recorded, out var claimSourceId))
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
