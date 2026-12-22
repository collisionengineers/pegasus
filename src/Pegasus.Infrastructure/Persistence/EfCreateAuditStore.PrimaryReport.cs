using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Operations;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>What Create audit and Undo audit do alike to the primary report.</summary>
public sealed partial class EfCreateAuditStore
{
    /// <summary>
    /// The act's decision, and the sends in flight that spared an affected
    /// report: if they fail, that report goes stale after all
    /// (<see cref="EfStaffMailSendStore"/> reads <see cref="ResultJson"/>).
    /// </summary>
    private sealed record PrimaryReportChange(
        AuditPrimaryReportIntent Intent, Guid[] SendingOperationIds, Guid[] AffectedPrimaryGenerationIds)
    {
        public string ResultJson(Guid auditWorkId) => JsonSerializer.Serialize(new
        {
            PrimaryReportIntent = Intent.ToString(),
            AuditWorkId = auditWorkId,
            SendingOperationIds,
            AffectedPrimaryGenerationIds
        });
    }

    /// <summary>
    /// Stales the primary work's current report where <paramref name="changedParts"/>
    /// alters what it prints, unless any version of it has been sent or may
    /// have left. Runs before the act changes the works, so the sends are read
    /// as they stood.
    /// </summary>
    private static async Task<PrimaryReportChange> ChangePrimaryReportAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        Guid primaryWorkId,
        IAuditWorkRequest request,
        Func<AssessmentReportSnapshot, ReportCourtParts> changedParts,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var currentIds = await context.Set<CaseReportGenerationEntity>().AsNoTracking()
            .Where(item => item.WorkId == primaryWorkId && item.SupersededById == null
                && item.State != nameof(CaseReportGenerationState.Stale))
            .Select(item => item.Id).ToArrayAsync(cancellationToken);
        var affected = new List<CaseReportGenerationRecord>();
        foreach (var generationId in currentIds)
        {
            var generation = await EfCaseReportGenerationStore.LoadRecordAsync(
                context, request.CaseId, generationId, cancellationToken);
            if (generation is not null && CourtPartsPolicy.ChangesReport(
                changedParts(generation.Snapshot.Report), generation.Snapshot.Report))
            {
                affected.Add(generation);
            }
        }

        var sent = affected.Count != 0 && await EfCaseReportSendHistoryQueries.AnySendAsync(
            context, request.CaseId, primaryWorkId, cancellationToken);
        Guid[] sendingOperations = sent
            ? await context.Set<StaffMailSendOperationEntity>().AsNoTracking()
                .Where(send => send.Purpose == StaffMailPurpose.CaseReport && send.State == StaffMailState.Sending
                    && context.Set<CaseReportGenerationEntity>().Any(generation => generation.WorkId == primaryWorkId
                        && (generation.Id == send.ContextId || generation.Id == send.SecondContextId)))
                .Select(send => send.Id).ToArrayAsync(cancellationToken)
            : [];
        var deliverable = sent ? null : affected.FirstOrDefault(CaseReportDeliveryPolicy.IsDeliverable);
        if (request.ConfirmsReplacement && request.ConfirmedReplacement != deliverable?.Id)
        {
            throw new CaseVersionConflictException(request.CaseId, request.ExpectedVersion, workflow.Version);
        }

        var intent = sent || affected.Count == 0 ? AuditPrimaryReportIntent.None
            : deliverable is not null && request.RendersReplacement ? AuditPrimaryReportIntent.Replace
            : AuditPrimaryReportIntent.Stale;
        if (intent != AuditPrimaryReportIntent.None)
        {
            await EfCaseReportGenerationStore.MarkWorkStaleAsync(context, request.CaseId, primaryWorkId,
                CaseReportStaleReasons.ReportContentChanged, now, cancellationToken);
        }

        return new(intent, sendingOperations,
            sendingOperations.Length == 0 ? [] : [.. affected.Select(item => item.Id)]);
    }

    /// <summary>
    /// Ends the write. A replacement is pressed under the same lease, so the
    /// lease stays for it; a continuing session is given its next token.
    /// </summary>
    private static string? CompleteWrite(
        CaseWorkflowEntity workflow, IAuditWorkRequest request, AuditPrimaryReportIntent intent, DateTimeOffset now)
    {
        var replaces = intent == AuditPrimaryReportIntent.Replace;
        if (replaces && request.ContinuesSession)
        {
            return CaseMutationGuard.CompleteSessionWrite(workflow, true, now)?.Token;
        }

        CaseMutationGuard.Complete(workflow, keepsLease: replaces);
        return null;
    }

    /// <summary>The documents a replacement press recorded under the act's own keys.</summary>
    private static async Task<(AuditPrimaryReportObservation Observed, IReadOnlyList<AuditReplacementDocument> Documents)>
        ReadReplacementAsync(
            PegasusDbContext context,
            Guid caseId,
            AuditPrimaryReportIntent intent,
            Func<CaseReportArtifactKind, string> keyFor,
            CancellationToken cancellationToken)
    {
        if (intent != AuditPrimaryReportIntent.Replace)
        {
            return (AuditPrimaryReportObservation.NotMade, []);
        }

        var documents = new List<AuditReplacementDocument>();
        foreach (var kind in Enum.GetValues<CaseReportArtifactKind>())
        {
            var key = keyFor(kind);
            var artifact = await context.Set<GeneratedCaseArtifactEntity>().AsNoTracking()
                .SingleOrDefaultAsync(item => item.OperationKey == key, cancellationToken);
            if (artifact is null)
            {
                continue;
            }

            var generation = await EfCaseReportGenerationStore.LoadRecordAsync(context, caseId, artifact.GenerationId, cancellationToken)
                ?? throw new InvalidDataException("The report generation is unavailable.");
            var record = generation.Artifacts.Single(item => item.Id == artifact.Id);
            documents.Add(new(kind, null, generation.Id, [], record.Filing, record.FailureCode,
                CaseReportDeliveryPolicy.IsDeliverable(record)));
        }

        var report = documents.SingleOrDefault(item => item.Kind == CaseReportArtifactKind.AssessmentReport);
        var observed = report?.IsRecorded == true ? AuditPrimaryReportObservation.Made : report?.Filing switch
        {
            CaseReportArtifactFiling.Stored => AuditPrimaryReportObservation.Made,
            CaseReportArtifactFiling.StorageFailed => AuditPrimaryReportObservation.Failed,
            CaseReportArtifactFiling.NotProduced or null => AuditPrimaryReportObservation.NotMade,
            _ => AuditPrimaryReportObservation.Pending
        };
        return (observed, documents);
    }

    /// <summary>The caller's own live session, for a replay that must not claim another.</summary>
    private async Task<string?> RetainedTokenAsync(
        PegasusDbContext context, IAuditWorkRequest request, CancellationToken cancellationToken)
    {
        if (!request.ContinuesSession)
        {
            return null;
        }

        var workflow = await context.CaseWorkflows.AsNoTracking()
            .SingleOrDefaultAsync(item => item.CaseId == request.CaseId, cancellationToken);
        return workflow is not null && CaseEditAuthority.CanResume(
            CaseMutationGuard.RetainedHolderKind(workflow.EditLeaseHolderKind), workflow.EditLeaseHolder,
            workflow.EditLeaseExpiresAtUtc, request.Actor, timeProvider.GetUtcNow())
                ? CaseMutationGuard.RetainedLeaseToken(workflow)
                : null;
    }
}
