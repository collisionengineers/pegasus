using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// Fills an Audit's Original report cells and its Inspection date, inside the
/// caller's transaction — the Case's acceptance or the Mark as original
/// report — as <see cref="OriginalReportPrefillPolicy"/> decides. A cell staff
/// recorded is never touched, and only an Outcome the report leaves blank is
/// cleared; each value lands as
/// <see cref="OriginalReportPrefillPolicy.RecorderId"/>, until staff change it.
/// </summary>
internal static class OriginalReportPrefillWriter
{
    /// <summary>
    /// Returns the cells it changed, each with its value before and after, for
    /// the caller's history record. A verdict an earlier fill left in Outcome
    /// goes when <paramref name="reading"/> conflicts with it. The cells in
    /// <paramref name="kept"/> came back with the report and stay as they are.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, (string? Before, string? After)>> ApplyAsync(
        PegasusDbContext context,
        Guid workId,
        OriginalReportReading? reading,
        AuditAssessment? intakeVerdict,
        IReadOnlySet<string>? kept,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var writes = OriginalReportPrefillPolicy.Writes(reading, intakeVerdict)
            .Where(item => kept is null || !kept.Contains(item.Key))
            .ToDictionary(StringComparer.Ordinal);
        var written = new Dictionary<string, (string? Before, string? After)>(StringComparer.Ordinal);
        var leavesOutcomeBlank = reading is not null
            && !writes.ContainsKey(AssessmentVocabulary.OriginalReportOutcome)
            && kept?.Contains(AssessmentVocabulary.OriginalReportOutcome) is not true;
        string[] paths = leavesOutcomeBlank
            ? [.. writes.Keys, AssessmentVocabulary.OriginalReportOutcome]
            : [.. writes.Keys];
        if (paths.Length == 0)
        {
            return written;
        }

        var rows = await context.CaseAssessmentFields
            .Where(item => item.WorkId == workId && paths.Contains(item.FieldPath))
            .ToListAsync(cancellationToken);
        foreach (var (path, value) in writes)
        {
            var existing = rows.SingleOrDefault(item => item.FieldPath == path);
            if (!AssessmentPolicy.FillLands(AssessmentFieldWriter.RecordedByKind(existing), existing?.RecordedBy)
                || string.Equals(existing?.Value, value, StringComparison.Ordinal))
            {
                continue;
            }

            var before = existing?.Value;
            AssessmentFieldWriter.Write(
                context, workId, existing, path, value,
                ActorKind.Automation, OriginalReportPrefillPolicy.RecorderId, now);
            written[path] = (before, value);
        }

        if (leavesOutcomeBlank
            && rows.SingleOrDefault(item => item.FieldPath == AssessmentVocabulary.OriginalReportOutcome) is { } verdict
            && AssessmentPolicy.FillLands(AssessmentFieldWriter.RecordedByKind(verdict), verdict.RecordedBy))
        {
            context.CaseAssessmentFields.Remove(verdict);
            written[verdict.FieldPath] = (verdict.Value, null);
        }

        return written;
    }

    /// <summary>
    /// Gives a standalone Audit's work the date of its original report as its
    /// Inspection date (<see cref="OriginalReportPrefillPolicy.InspectionDate"/>),
    /// in place of a date the instruction or an earlier report gave, never one
    /// staff set, cleared or typed
    /// (<see cref="OriginalReportPrefillPolicy.FillsInspectionDate"/>). It lands
    /// as intake evidence, as the mileage does. Returns the value before and
    /// after, or null when nothing changed.
    /// </summary>
    public static (string? Before, string After)? FillInspectionDate(
        CaseDataSnapshotEntity snapshot,
        DateOnly? reportDate,
        string sourceIdentity,
        string sourceLabel)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (reportDate is not { } date)
        {
            return null;
        }

        var value = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var rows = snapshot.Fields
            .Where(item => item.FieldName == CaseDataFieldNames.InspectionDate)
            .ToArray();
        var fact = rows.SingleOrDefault(item => item.ValueKind == CaseDataCodes.Fact);
        if (!OriginalReportPrefillPolicy.FillsInspectionDate(
                rows.Any(item => item.ValueKind == CaseDataCodes.Confirmed),
                fact?.SourceKind == CaseDataCodes.StaffCorrection)
            || fact?.Value == value)
        {
            return null;
        }

        var before = fact?.Value;
        if (fact is null)
        {
            snapshot.Fields.Add(new()
            {
                WorkId = snapshot.WorkId,
                Snapshot = snapshot,
                FieldName = CaseDataFieldNames.InspectionDate,
                ValueKind = CaseDataCodes.Fact,
                ValueType = CaseDataCodes.Date,
                Value = value,
                SourceKind = CaseDataCodes.IntakeEvidence,
                SourceIdentity = sourceIdentity,
                SourceLabel = sourceLabel,
                PolicyKey = OriginalReportPrefillPolicy.InspectionDatePolicyKey,
                PolicyVersion = OriginalReportPrefillPolicy.InspectionDatePolicyVersion
            });
        }
        else
        {
            fact.Value = value;
            fact.SourceKind = CaseDataCodes.IntakeEvidence;
            fact.SourceIdentity = sourceIdentity;
            fact.SourceLabel = sourceLabel;
            fact.PolicyKey = OriginalReportPrefillPolicy.InspectionDatePolicyKey;
            fact.PolicyVersion = OriginalReportPrefillPolicy.InspectionDatePolicyVersion;
        }

        return (before, value);
    }

}
