using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Reports;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// Which of an Audit's reports its four Original report cells belong to.
/// <paramref name="OccurrenceId"/> is null for the report intake identified
/// while custody has still to file it: the Case was created with its values.
/// </summary>
internal sealed record FirstOriginalReport(Guid? OccurrenceId);

/// <summary>
/// A marked report a Case save names. <paramref name="HoldsDetails"/> is true
/// for a standalone Audit's first, whose four details are the Audit's cells.
/// </summary>
internal sealed record SavedOriginalReport(Guid OccurrenceId, bool HoldsDetails);

/// <summary>
/// The one writer of what a marked original report printed. Each value has one
/// home: the four details of a standalone Audit's first marked report are the
/// Audit's own cells, and every other value of a marked report is a row of its
/// own (<see cref="OriginalReportValueEntity"/>). An act that changes which
/// report is first moves the details between the two, inside the caller's
/// transaction and under the Case's workflow lock.
/// </summary>
internal static class OriginalReportValueStore
{
    /// <summary>
    /// The recorder of a detail a report had blank when its cells were given
    /// up. It is no system fill's, so a later reading leaves the blank as it
    /// was left.
    /// </summary>
    private const string BlankRecorderId = "original-report-blank";

    private static readonly string[] DetailPaths =
    [
        AssessmentVocabulary.OriginalReportAssessor,
        AssessmentVocabulary.OriginalReportDate,
        AssessmentVocabulary.OriginalReportRoadworthiness,
        AssessmentVocabulary.OriginalReportOutcome
    ];

    /// <summary>
    /// The report whose details are in the Case's cells, or null when no
    /// report's are: the Case is not a standalone Audit, or has no marked
    /// report. Intake's own report is first until it is filed, then the marked
    /// reports in the order they were marked. Unsaved changes are not read.
    /// </summary>
    public static async Task<FirstOriginalReport?> FirstAsync(
        PegasusDbContext context,
        CaseEntity caseEntity,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(caseEntity);
        if (!OriginalReportPolicy.KeepsFirstReportsDetails(CaseTypeCodes.Parse(caseEntity.Type)))
        {
            return null;
        }

        // The Case's custody is confirmed in the transaction that files its
        // instruction's attachments, the identified report among them.
        if (caseEntity.StandaloneAuditEvidenceId is not null
            && EfCaseQueryStore.ParseCustodyState(caseEntity.CustodyState) != CaseCustodyState.Confirmed)
        {
            return new(OccurrenceId: null);
        }

        return await InMarkOrder(EfDocumentCustodyStore.CurrentAuditReports(context, caseEntity.Id))
                .Select(item => (Guid?)item.Id)
                .FirstOrDefaultAsync(cancellationToken) is { } occurrenceId
            ? new(occurrenceId)
            : null;
    }

    /// <summary>
    /// A Case's marked reports in the order they were marked. One with no time
    /// was filed as the original report at intake, or marked before the time
    /// was kept, and comes first.
    /// </summary>
    public static IOrderedQueryable<DocumentOccurrenceEntity> InMarkOrder(IQueryable<DocumentOccurrenceEntity> reports) =>
        reports
            .OrderBy(item => item.OriginalReportMarkedAtUtc)
            .ThenBy(item => item.RecordedAtUtc)
            .ThenBy(item => item.Ordinal)
            .ThenBy(item => item.Id);

    /// <summary>
    /// A Case's marked reports with every value each has, from wherever it is
    /// kept. A value somebody cleared is absent, as one never read is. Which
    /// report is first and the values are separate reads, and every act that
    /// moves a value between reports moves the Case's version, so a list read
    /// across one is read again.
    /// </summary>
    public static async Task<IReadOnlyList<MarkedOriginalReport>> ListAsync(
        PegasusDbContext context,
        Guid caseId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var version = await VersionAsync();
        while (true)
        {
            var reports = await ListOnceAsync(context, caseId, cancellationToken);
            var after = await VersionAsync();
            if (after == version)
            {
                return reports;
            }

            version = after;
        }

        Task<long> VersionAsync() => context.CaseWorkflows
            .Where(item => item.CaseId == caseId)
            .Select(item => item.Version)
            .SingleOrDefaultAsync(cancellationToken);
    }

    private static async Task<IReadOnlyList<MarkedOriginalReport>> ListOnceAsync(
        PegasusDbContext context,
        Guid caseId,
        CancellationToken cancellationToken)
    {
        var reports = await InMarkOrder(EfDocumentCustodyStore.CurrentAuditReports(context, caseId))
            .Select(item => new { item.Id, item.VersionId, item.OriginalReportReadState })
            .ToArrayAsync(cancellationToken);
        if (reports.Length == 0)
        {
            return [];
        }

        var versionIds = reports.Select(item => item.VersionId).ToArray();
        var fileNames = await context.Set<DocumentVersionEntity>()
            .Where(item => versionIds.Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, item => item.FileName, cancellationToken);
        var occurrenceIds = reports.Select(item => item.Id).ToArray();
        var rows = await context.OriginalReportValues.AsNoTracking()
            .Where(item => occurrenceIds.Contains(item.OccurrenceId) && item.Value != null)
            .OrderBy(item => item.Position)
            .ToArrayAsync(cancellationToken);
        var caseEntity = await context.Cases.AsNoTracking()
            .SingleAsync(item => item.Id == caseId, cancellationToken);
        var first = await FirstAsync(context, caseEntity, cancellationToken);
        var details = first?.OccurrenceId is null
            ? []
            : await context.CaseAssessmentFields.AsNoTracking()
                .Where(item => item.WorkId == caseId && DetailPaths.Contains(item.FieldPath))
                .ToArrayAsync(cancellationToken);
        return
        [
            .. reports.Select(report =>
            {
                var kept = rows.Where(row => row.OccurrenceId == report.Id).ToArray();
                var values = kept
                    .Where(row => row.FieldPath != OriginalReportFields.ValuationAdjustment)
                    .ToDictionary(row => row.FieldPath, row => row.Value!, StringComparer.Ordinal);
                if (report.Id == first?.OccurrenceId)
                {
                    foreach (var detail in details)
                    {
                        values[detail.FieldPath] = detail.Value;
                    }
                }

                return new MarkedOriginalReport(
                    report.Id,
                    fileNames[report.VersionId],
                    report.OriginalReportReadState,
                    values,
                    [
                        .. kept.Where(row => row.FieldPath == OriginalReportFields.ValuationAdjustment)
                            .Select(row => new OriginalReportAdjustment(row.Label, row.Value!))
                    ]);
            })
        ];
    }

    /// <summary>The time a report marked now takes: after every other mark on the Case.</summary>
    public static async Task<DateTimeOffset> NextMarkTimeAsync(
        PegasusDbContext context,
        Guid caseId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var last = await context.Set<DocumentOccurrenceEntity>()
            .Where(item => item.CaseId == caseId && item.OriginalReportMarkedAtUtc != null)
            .MaxAsync(item => item.OriginalReportMarkedAtUtc, cancellationToken);
        return last is { } time && time >= now ? time.AddTicks(1) : now;
    }

    /// <summary>
    /// Moves the details after a saved change that may have changed which
    /// report is first. The report that was first takes its four cells into
    /// rows of its own, blanks included, so it comes back as it was left; the
    /// one now first brings its own into the cells. With no report before it,
    /// the cells hold no report's values, so nothing staff recorded there is
    /// replaced. With none left, the cells are emptied, and the verdict an
    /// Audit was declared with fills Repairable status again. Saves what it
    /// changes, and returns the report now first.
    /// </summary>
    public static async Task<FirstOriginalReport?> SettleFirstReportAsync(
        PegasusDbContext context,
        CaseEntity caseEntity,
        FirstOriginalReport? before,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var after = await FirstAsync(context, caseEntity, cancellationToken);
        if (after == before)
        {
            return after;
        }

        var cells = await context.CaseAssessmentFields
            .Where(item => item.WorkId == caseEntity.Id && DetailPaths.Contains(item.FieldPath))
            .ToDictionaryAsync(item => item.FieldPath, StringComparer.Ordinal, cancellationToken);
        if (before?.OccurrenceId is { } outgoing)
        {
            var kept = await DetailRowsAsync(context, outgoing, cancellationToken);
            foreach (var path in DetailPaths)
            {
                var cell = cells.GetValueOrDefault(path);
                Write(
                    context,
                    outgoing,
                    kept.GetValueOrDefault(path),
                    path,
                    position: 0,
                    cell?.Value,
                    label: null,
                    cell?.RecordedByKind ?? nameof(ActorKind.Automation),
                    cell?.RecordedBy ?? BlankRecorderId,
                    cell?.RecordedAtUtc ?? now);
            }
        }

        var incoming = after?.OccurrenceId is { } occurrenceId
            ? await DetailRowsAsync(context, occurrenceId, cancellationToken)
            : [];
        foreach (var path in DetailPaths)
        {
            var cell = cells.GetValueOrDefault(path);
            var row = incoming.GetValueOrDefault(path);
            if (row is not null)
            {
                context.OriginalReportValues.Remove(row);
            }

            var staffs = before is null && cell is not null
                && !AssessmentPolicy.FillLands(AssessmentFieldWriter.RecordedByKind(cell), cell.RecordedBy);
            if (staffs)
            {
                continue;
            }

            if (row?.Value is { } value)
            {
                AssessmentFieldWriter.Write(
                    context, caseEntity.Id, cell, path, value,
                    Enum.Parse<ActorKind>(row.RecordedByKind), row.RecordedBy, row.RecordedAtUtc);
            }
            else if (cell is not null && (before is not null || row is not null))
            {
                context.CaseAssessmentFields.Remove(cell);
            }
        }

        await context.SaveChangesAsync(cancellationToken);
        if (after is null && DeclaredVerdict(caseEntity) is { } verdict)
        {
            await OriginalReportPrefillWriter.ApplyAsync(
                context, caseEntity.Id, reading: null, verdict, kept: null, now, cancellationToken);
            await context.SaveChangesAsync(cancellationToken);
        }

        return after;
    }

    /// <summary>
    /// Records what a marked report printed, and how its reading ended. Its
    /// details are recorded here only when <paramref name="withDetails"/> says
    /// they have no cells. A value somebody typed or cleared stays; the
    /// printed adjustments, which nobody edits, are replaced as one set. A
    /// reading that failed for now records nothing.
    /// </summary>
    public static async Task RecordReadAsync(
        PegasusDbContext context,
        DocumentOccurrenceEntity occurrence,
        OriginalReportRead read,
        bool withDetails,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(occurrence);
        ArgumentNullException.ThrowIfNull(read);
        if (read.State is not { } state)
        {
            return;
        }

        occurrence.OriginalReportReadState = state;
        OriginalReportFigure[] printed =
        [
            .. withDetails
                ? OriginalReportPrefillPolicy.Writes(read.Reading, intakeVerdict: null)
                    .Select(item => new OriginalReportFigure(item.Key, 0, item.Value))
                : [],
            .. read.Reading?.Figures ?? []
        ];
        var rows = await context.OriginalReportValues
            .Where(item => item.OccurrenceId == occurrence.Id)
            .ToListAsync(cancellationToken);
        foreach (var figure in printed)
        {
            var row = rows.SingleOrDefault(item =>
                item.FieldPath == figure.Path && item.Position == figure.Position);
            if (row is null
                || (AssessmentPolicy.FillLands(Enum.Parse<ActorKind>(row.RecordedByKind), row.RecordedBy)
                    && (row.Value != figure.Value || row.Label != figure.Label)))
            {
                Write(
                    context, occurrence.Id, row, figure.Path, figure.Position, figure.Value, figure.Label,
                    nameof(ActorKind.Automation), OriginalReportPrefillPolicy.RecorderId, now);
            }
        }

        if (state == OriginalReportReadState.Read)
        {
            var adjustments = printed.Count(figure => figure.Path == OriginalReportFields.ValuationAdjustment);
            context.OriginalReportValues.RemoveRange(rows.Where(item =>
                item.FieldPath == OriginalReportFields.ValuationAdjustment && item.Position >= adjustments));
        }
    }

    /// <summary>
    /// Gives an Audit of an original engineer's report the date of its first
    /// marked report as its Inspection date, never in place of a date staff
    /// set, and stales the primary report, which prints it, when it changed.
    /// A first report with no date, or none, leaves the Inspection date as it
    /// is. Reads the saved cells; returns the value before and after, or null
    /// when nothing changed.
    /// </summary>
    public static async Task<(string? Before, string After)?> FillInspectionDateAsync(
        PegasusDbContext context,
        CaseEntity caseEntity,
        FirstOriginalReport? first,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caseEntity);
        if (first?.OccurrenceId is not { } occurrenceId)
        {
            return null;
        }

        var dated = await FillInspectionDateFromAsync(
            context,
            caseEntity,
            occurrenceId,
            await context.CaseAssessmentFields
                .Where(item => item.WorkId == caseEntity.Id
                    && item.FieldPath == AssessmentVocabulary.OriginalReportDate)
                .Select(item => item.Value)
                .SingleOrDefaultAsync(cancellationToken),
            cancellationToken);
        if (dated is not null)
        {
            await EfCaseReportGenerationStore.MarkWorkStaleAsync(
                context,
                caseEntity.Id,
                caseEntity.Id,
                CaseReportStaleReasons.AssessmentFactsChanged,
                now,
                cancellationToken);
        }

        return dated;
    }

    /// <summary>
    /// The same from <paramref name="printedDate"/>, the first report's date as
    /// its cell holds it or is about to; staling the report is the caller's.
    /// </summary>
    public static async Task<(string? Before, string After)?> FillInspectionDateFromAsync(
        PegasusDbContext context,
        CaseEntity caseEntity,
        Guid occurrenceId,
        string? printedDate,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caseEntity);
        if (OriginalReportPrefillPolicy.InspectionDateOf(printedDate) is not { } reportDate
            || !OriginalReportPolicy.GivesMileageAndInspectionDate(
                CaseTypeCodes.Parse(caseEntity.Type),
                PrincipalAuditWorkflowPolicy.Parse(caseEntity.AuditWorkflow)))
        {
            return null;
        }

        // Tracked, so the field the fill adds or changes is saved with the rest.
        var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: true)
            .SingleOrDefaultAsync(item => item.WorkId == caseEntity.Id, cancellationToken);
        if (snapshot is null)
        {
            return null;
        }

        var report = await (
                from occurrence in context.Set<DocumentOccurrenceEntity>()
                join version in context.Set<DocumentVersionEntity>()
                    on occurrence.VersionId equals version.Id
                where occurrence.Id == occurrenceId
                select new { version.Id, version.FileName })
            .SingleAsync(cancellationToken);
        return OriginalReportPrefillWriter.FillInspectionDate(
            snapshot, reportDate, report.Id.ToString("D"), report.FileName);
    }

    /// <summary>
    /// The marked report a Case save names. A document that is not one of this
    /// Case's current marked reports is refused: it was unmarked, replaced or
    /// removed after the page opened.
    /// </summary>
    public static async Task<SavedOriginalReport> ForSaveAsync(
        PegasusDbContext context,
        CaseEntity caseEntity,
        Guid occurrenceId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caseEntity);
        if (!await EfDocumentCustodyStore.CurrentAuditReports(context, caseEntity.Id)
                .AnyAsync(item => item.Id == occurrenceId, cancellationToken))
        {
            throw new InvalidOperationException("The document occurrence is unavailable.");
        }

        var first = await FirstAsync(context, caseEntity, cancellationToken);
        return new(occurrenceId, first?.OccurrenceId == occurrenceId);
    }

    /// <summary>
    /// Writes the changed values of a marked report, each in its one home. A
    /// figure that is cleared keeps its row, so no later reading fills it
    /// again. <paramref name="primaryFields"/> are the primary work's tracked
    /// fields when the save already holds them. Returns the values before and
    /// after for the Case's history.
    /// </summary>
    public static async Task<(Dictionary<string, object?> Before, Dictionary<string, object?> After)> SaveAsync(
        PegasusDbContext context,
        Guid caseId,
        SavedOriginalReport report,
        IReadOnlyDictionary<string, string?> changes,
        List<CaseAssessmentFieldEntity>? primaryFields,
        ActionActor actor,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(changes);
        ArgumentNullException.ThrowIfNull(actor);
        var inCells = changes
            .Where(item => report.HoldsDetails && DetailPaths.Contains(item.Key))
            .ToDictionary(StringComparer.Ordinal);
        var (before, after) = AssessmentWriteSet.Apply(
            context,
            caseId,
            primaryFields ?? await context.CaseAssessmentFields
                .Where(item => item.WorkId == caseId && DetailPaths.Contains(item.FieldPath))
                .ToListAsync(cancellationToken),
            inCells,
            actor,
            now);
        var rows = await context.OriginalReportValues
            .Where(item => item.OccurrenceId == report.OccurrenceId && item.Position == 0)
            .ToDictionaryAsync(item => item.FieldPath, StringComparer.Ordinal, cancellationToken);
        foreach (var (path, value) in changes.Where(item => !inCells.ContainsKey(item.Key)))
        {
            var row = rows.GetValueOrDefault(path);
            before[path] = row?.Value;
            after[path] = value;
            if (row is null || row.Value != value)
            {
                Write(
                    context, report.OccurrenceId, row, path, position: 0, value, label: null,
                    actor.Kind.ToString(), actor.SubjectId, now);
            }
        }

        return (before, after);
    }

    /// <summary>
    /// The details the report keeps with it, blanks somebody left included: a
    /// report that was first before has all four, and another marked one those
    /// it printed or staff changed.
    /// </summary>
    public static async Task<IReadOnlySet<string>> KeptDetailsAsync(
        PegasusDbContext context,
        Guid occurrenceId,
        CancellationToken cancellationToken) =>
        (await DetailRowsAsync(context, occurrenceId, cancellationToken)).Keys.ToHashSet(StringComparer.Ordinal);

    /// <summary>The verdict an Audit was declared with when it came with no report; otherwise null.</summary>
    public static AuditAssessment? DeclaredVerdict(CaseEntity caseEntity)
    {
        ArgumentNullException.ThrowIfNull(caseEntity);
        return caseEntity is { StandaloneAuditEvidenceId: null, StandaloneAuditAssessment: { } verdict }
            ? AuditAssessmentCode.Parse(verdict)
            : null;
    }

    private static Task<Dictionary<string, OriginalReportValueEntity>> DetailRowsAsync(
        PegasusDbContext context,
        Guid occurrenceId,
        CancellationToken cancellationToken) =>
        context.OriginalReportValues
            .Where(item => item.OccurrenceId == occurrenceId && DetailPaths.Contains(item.FieldPath))
            .ToDictionaryAsync(item => item.FieldPath, StringComparer.Ordinal, cancellationToken);

    private static void Write(
        PegasusDbContext context,
        Guid occurrenceId,
        OriginalReportValueEntity? existing,
        string path,
        int position,
        string? value,
        string? label,
        string recordedByKind,
        string recordedBy,
        DateTimeOffset recordedAtUtc)
    {
        if (existing is null)
        {
            context.OriginalReportValues.Add(new()
            {
                OccurrenceId = occurrenceId,
                FieldPath = path,
                Position = position,
                Value = value,
                Label = label,
                RecordedByKind = recordedByKind,
                RecordedBy = recordedBy,
                RecordedAtUtc = recordedAtUtc
            });
            return;
        }

        existing.Value = value;
        existing.Label = label;
        existing.RecordedByKind = recordedByKind;
        existing.RecordedBy = recordedBy;
        existing.RecordedAtUtc = recordedAtUtc;
    }
}

/// <summary>The marked reports as the Case page and the connector read them.</summary>
internal sealed class EfMarkedOriginalReportQueries(
    IDbContextFactory<PegasusDbContext> contextFactory) : IMarkedOriginalReportQueries
{
    public async Task<IReadOnlyList<MarkedOriginalReport>> ListAsync(Guid caseId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await OriginalReportValueStore.ListAsync(context, caseId, cancellationToken);
    }
}
