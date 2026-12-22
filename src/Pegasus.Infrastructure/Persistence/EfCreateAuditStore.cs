using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Custody;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Operations;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// Creates the Audit work of an Inspection + Audit Case or a standalone Audit
/// Case (Original engineer report workflow) in one transaction under the Case's
/// workflow lock: the Audit work row, the primary report's approval and sent
/// evidence moved onto the primary work, the Case back in Report preparation
/// with its Engineers, the <c>a.</c> or <c>ap.</c> Audit reference, a copy of
/// the primary work's data into the Audit work (excluding third-party
/// <c>original_report.*</c> fields), and the custody work that creates the
/// Audit's subfolder. Replays return the committed result.
/// </summary>
public sealed class EfCreateAuditStore(
    IDbContextFactory<PegasusDbContext> contextFactory,
    TimeProvider timeProvider) : ICreateAuditStore
{
    internal const string EventKind = "audit_created";

    public async Task<CreateAuditOutcome> CreateAsync(
        CreateAuditRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, request.CaseId, cancellationToken);

        if (await context.CaseEditLeaseOperations.AsNoTracking().AnyAsync(
                item => item.CaseId == request.CaseId && item.OperationKey == request.OperationKey,
                cancellationToken))
        {
            throw new CaseOperationConflictException(request.CaseId, request.OperationKey);
        }

        // A replay is answered from the committed record before the workflow is read:
        // it needs only the Case's identity, not the tracked workflow.
        var replay = await context.CaseWorkflowEvents.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.CaseId == request.CaseId && item.OperationKey == request.OperationKey,
                cancellationToken);
        if (replay is not null)
        {
            // One read: the Case's identity (the hash check's reference and the answer's
            // Audit reference) and its Audit work's id.
            var committed = await context.Cases.AsNoTracking()
                .Where(item => item.Id == request.CaseId)
                .Select(item => new
                {
                    Identity = new CaseIdentity(
                        item.Id, item.Principal.Code, item.Year, item.Sequence, item.Reference, item.AuditReference),
                    AuditWorkId = item.Works
                        .Where(work => work.Kind == CaseWorkKinds.Audit)
                        .Select(work => (Guid?)work.Id)
                        .FirstOrDefault()
                })
                .SingleAsync(cancellationToken);
            if (!string.Equals(replay.EventType, EventKind, StringComparison.Ordinal)
                || !CaseOperationReplay.FixedTimeEquals(
                    replay.RequestHash,
                    Fingerprint(request, CaseReferenceFormat.AuditReport(committed.Identity.Reference))))
            {
                throw new CaseOperationConflictException(request.CaseId, request.OperationKey);
            }

            var replayed = await ReplayAsync(
                context,
                request.CaseId,
                committed.Identity,
                committed.AuditWorkId
                    ?? throw new InvalidDataException($"Case '{request.CaseId}' has no Audit work."),
                replay.ResultJson,
                request,
                timeProvider.GetUtcNow(),
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return replayed;
        }

        var workflow = await context.CaseWorkflows
            .Include(item => item.Case).ThenInclude(item => item.Principal)
            .Include(item => item.DueWork)
            .SingleOrDefaultAsync(item => item.CaseId == request.CaseId, cancellationToken)
            ?? throw new KeyNotFoundException($"Case '{request.CaseId}' was not found.");
        var caseEntity = workflow.Case;
        var auditReference = CaseReferenceFormat.AuditReport(caseEntity.Reference);
        var identity = new CaseIdentity(
            caseEntity.Id,
            caseEntity.Principal.Code,
            caseEntity.Year,
            caseEntity.Sequence,
            caseEntity.Reference,
            caseEntity.AuditReference);
        var fingerprint = Fingerprint(request, auditReference);

        // Tracked: the primary row takes the Inspection report's evidence.
        var works = await context.CaseWorks
            .Where(item => item.CaseId == request.CaseId)
            .ToListAsync(cancellationToken);
        // The one Create audit rule, asked of what this transaction read: never
        // from Held or a closed disposition, whether the primary report was
        // sent does not matter, and the Claim Source's own rule last (for
        // Inspection + Audit Cases only, matching the read-side gate).
        var caseType = CaseTypeCodes.Parse(caseEntity.Type);
        var auditWorkflow = PrincipalAuditWorkflowPolicy.Parse(caseEntity.AuditWorkflow);
        var primaryWorkId = works.SingleOrDefault(item => item.Kind == CaseWorkKinds.Primary)?.Id;
        var limit = caseType == CaseType.InspectionAndAudit && primaryWorkId is { } inspectionWorkId
            ? await EfCaseAuditLimit.ReadAsync(context, inspectionWorkId, cancellationToken)
            : null;
        if (AuditPolicy.Refusal(
                caseType,
                Enum.Parse<CaseLifecycleState>(workflow.State),
                workflow.ArchivedAtUtc is not null,
                works.Any(item => item.Kind == CaseWorkKinds.Audit),
                workflow.AssignedEngineerId is not null,
                limit,
                auditWorkflow) is { } refusal)
        {
            throw new AuditCreationException(request.CaseId, refusal, limit);
        }

        // Return to Engineer's eligibility check: the Case goes back to its Engineer.
        CaseEngineerEligibilityPolicy.Require(
            await EfCaseEngineerEligibility.ReadAsync(context, workflow.AssignedEngineerId!.Value, cancellationToken));
        var now = timeProvider.GetUtcNow();
        CaseMutationGuard.RequireLease(workflow, request.Actor, request.EditLeaseToken, now);
        CaseMutationGuard.RequireWriteVersion(workflow, request.Actor, request.ExpectedVersion);

        var primary = works.SingleOrDefault(item => item.Kind == CaseWorkKinds.Primary)
            ?? throw new InvalidDataException($"Case '{request.CaseId}' has no primary work.");
        var currentIds = await context.Set<CaseReportGenerationEntity>().AsNoTracking()
            .Where(item => item.WorkId == primary.Id && item.SupersededById == null
                && item.State != nameof(CaseReportGenerationState.Stale))
            .Select(item => item.Id).ToArrayAsync(cancellationToken);
        var affected = new List<CaseReportGenerationRecord>();
        var omissions = CourtPartsOmissions.FromStorage(caseEntity.Principal.CourtPartsOmissions);
        foreach (var generationId in currentIds)
        {
            var generation = await EfCaseReportGenerationStore.LoadRecordAsync(
                context, request.CaseId, generationId, cancellationToken);
            if (generation is not null && CourtPartsPolicy.ChangesReport(
                omissions.For(generation.Snapshot.Report.Outcome) & ~generation.Snapshot.Report.OmittedCourtParts,
                generation.Snapshot.Report))
                affected.Add(generation);
        }
        var sent = affected.Count != 0 && await EfCaseReportSendHistoryQueries.AnySendAsync(
            context, request.CaseId, primary.Id, cancellationToken);
        Guid[] sendingOperations = sent
            ? await context.Set<StaffMailSendOperationEntity>().AsNoTracking()
                .Where(send => send.Purpose == StaffMailPurpose.CaseReport && send.State == StaffMailState.Sending
                    && context.Set<CaseReportGenerationEntity>().Any(generation => generation.WorkId == primary.Id
                        && (generation.Id == send.ContextId || generation.Id == send.SecondContextId)))
                .Select(send => send.Id).ToArrayAsync(cancellationToken)
            : [];
        var deliverable = sent ? null : affected.FirstOrDefault(CaseReportDeliveryPolicy.IsDeliverable);
        if (request.ConfirmsReplacement && request.ConfirmedReplacement != deliverable?.Id)
            throw new CaseVersionConflictException(request.CaseId, request.ExpectedVersion, workflow.Version);
        var intent = sent || affected.Count == 0 ? AuditPrimaryReportIntent.None
            : deliverable is not null && request.RendersReplacement ? AuditPrimaryReportIntent.Replace
            : AuditPrimaryReportIntent.Stale;
        if (intent != AuditPrimaryReportIntent.None)
            await EfCaseReportGenerationStore.MarkWorkStaleAsync(context, request.CaseId, primary.Id,
                CaseReportStaleReasons.ReportContentChanged, now, cancellationToken);
        var beforeVersion = workflow.Version;
        var beforeJson = JsonSerializer.Serialize(new
        {
            workflow.State,
            workflow.ReportApprovalId,
            workflow.ReportSentEvidenceId,
            caseEntity.AuditReference
        });

        var auditWork = new CaseWorkEntity
        {
            Id = Guid.NewGuid(),
            CaseId = caseEntity.Id,
            Case = caseEntity,
            Kind = CaseWorkKinds.Audit,
            CreatedAtUtc = now,
            HistoryCheckPreviousTotalLoss = primary.HistoryCheckPreviousTotalLoss
        };
        context.CaseWorks.Add(auditWork);

        // The Inspection report's approval and sent evidence stay with the
        // Inspection; the workflow is now the Audit's.
        primary.ReportApprovalId = workflow.ReportApprovalId;
        primary.ReportSentEvidenceId = workflow.ReportSentEvidenceId;
        workflow.ReportApprovalId = null;
        workflow.ReportSentEvidenceId = null;
        if (workflow.State != nameof(CaseLifecycleState.ReportPreparation))
        {
            workflow.State = nameof(CaseLifecycleState.ReportPreparation);
            workflow.StateEnteredAtUtc = now;
        }
        workflow.ClosureOutcome = null;
        CaseChaseState.Stop(workflow);
        caseEntity.AuditReference = auditReference;

        // The Inspection's outcome decides which of its decisions the Audit
        // makes again.
        var inspectionOutcome = await context.CaseAssessmentFields.AsNoTracking()
            .Where(item => item.WorkId == primary.Id && item.FieldPath == AssessmentVocabulary.Outcome)
            .Select(item => item.Value)
            .SingleOrDefaultAsync(cancellationToken);
        var resets = AuditPolicy.ResetsFor(inspectionOutcome);
        var opened = AuditPolicy.OpenedFieldPaths(resets);

        await CopyDataAsync(context, primary.Id, auditWork.Id, cancellationToken);
        var reconsiderMileage = await WorkMileageCandidateCopier.CopyAsync(context, primary.Id, auditWork.Id, cancellationToken);
        var auditData = context.CaseDataSnapshots.Local.Single(item => item.WorkId == auditWork.Id);
        await WorkMileageWriter.ReconsiderAsync(context, caseEntity.Id, auditWork.Id, auditData.Fields,
            reconsiderMileage, now, cancellationToken);
        await CopyAssessmentFieldsAsync(
            context, primary.Id, auditWork.Id, opened, resets.OpenValuation, cancellationToken);
        await CopySpecificationsAsync(context, primary.Id, auditWork.Id, resets.OpenRepairSpec, cancellationToken);
        var guideValuationIds = await CopyValuationsAsync(context, primary.Id, auditWork.Id, cancellationToken);
        if (!resets.OpenValuation)
        {
            await CopyAppliedValuationsAsync(
                context, caseEntity.Id, primary.Id, auditWork.Id, guideValuationIds, cancellationToken);
        }

        await CopyReportWordingsAsync(context, primary.Id, auditWork.Id, cancellationToken);

        var custodyWork = new ExternalWorkItemEntity
        {
            Id = Guid.NewGuid(),
            CaseId = caseEntity.Id,
            Case = caseEntity,
            Kind = ExternalWorkKinds.CreateAuditReferenceCustody,
            OperationKey = CustodyOperationKey(caseEntity.Id),
            State = ExternalWorkStatePersistence.Pending,
            AttemptCount = 0,
            DueAtUtc = now,
            AuditFolderCreationToken = CustodyCreationOwner.Create()
        };
        context.ExternalWorkItems.Add(custodyWork);

        var actorName = await ActorNameAsync(context, request.Actor, cancellationToken);
        string? issuedToken = null;
        if (intent == AuditPrimaryReportIntent.Replace && request.ContinuesSession)
            issuedToken = CaseMutationGuard.CompleteSessionWrite(workflow, true, now)?.Token;
        else
            CaseMutationGuard.Complete(workflow, keepsLease: intent == AuditPrimaryReportIntent.Replace);
        CaseMutationHistory.Add(
            context,
            workflow,
            request.Actor,
            request.OperationKey,
            AuditPolicy.HistoryLine(auditReference, actorName),
            EventKind,
            fingerprint,
            beforeVersion,
            workflow.Version,
            beforeJson,
            JsonSerializer.Serialize(new
            {
                workflow.State,
                AuditWorkId = auditWork.Id,
                AuditReference = auditReference,
                PrimaryReportApprovalId = primary.ReportApprovalId,
                PrimaryReportSentEvidenceId = primary.ReportSentEvidenceId,
                PrimaryReportIntent = intent.ToString(),
                workflow.AssignedEngineerId,
                workflow.SignOffEngineerId
            }),
            "create-audit-v1",
            now,
            resultJson: JsonSerializer.Serialize(new
            {
                PrimaryReportIntent = intent.ToString(), AuditWorkId = auditWork.Id,
                SendingOperationIds = sendingOperations,
                AffectedPrimaryGenerationIds = sendingOperations.Length == 0 ? Array.Empty<Guid>() : affected.Select(item => item.Id).ToArray()
            }));

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(
            new CreateAuditResult(identity with { AuditReference = auditReference }, auditWork.Id, auditReference, IsReplay: false)
                { Intent = intent, IssuedSessionToken = issuedToken, CommittedVersion = workflow.Version },
            custodyWork.Id);
    }

    private static async Task<CreateAuditOutcome> ReplayAsync(
        PegasusDbContext context,
        Guid caseId,
        CaseIdentity identity,
        Guid auditWorkId,
        string? resultJson,
        CreateAuditRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var auditReference = identity.AuditReference
            ?? throw new InvalidDataException($"Case '{caseId}' has an Audit work without its Audit reference.");
        var operationKey = CustodyOperationKey(caseId);
        var custodyWorkId = await context.ExternalWorkItems.AsNoTracking()
            .Where(item => item.OperationKey == operationKey)
            .Select(item => item.Id)
            .SingleAsync(cancellationToken);
        var intent = AuditPrimaryReportIntent.None;
        if (resultJson is not null)
        {
            using var result = JsonDocument.Parse(resultJson);
            if (result.RootElement.TryGetProperty("PrimaryReportIntent", out var stored))
                intent = Enum.Parse<AuditPrimaryReportIntent>(stored.GetString()!);
        }
        var documents = new List<AuditReplacementDocument>();
        if (intent == AuditPrimaryReportIntent.Replace)
        {
            foreach (var kind in Enum.GetValues<CaseReportArtifactKind>())
            {
                var key = AuditReplacementKeys.For(auditWorkId, kind);
                var artifact = await context.Set<GeneratedCaseArtifactEntity>().AsNoTracking()
                    .SingleOrDefaultAsync(item => item.OperationKey == key, cancellationToken);
                if (artifact is null) continue;
                var generation = await EfCaseReportGenerationStore.LoadRecordAsync(context, caseId, artifact.GenerationId, cancellationToken)
                    ?? throw new InvalidDataException("The report generation is unavailable.");
                var record = generation.Artifacts.Single(item => item.Id == artifact.Id);
                documents.Add(new(kind, null, generation.Id, [], record.Filing, record.FailureCode,
                    CaseReportDeliveryPolicy.IsDeliverable(record)));
            }
        }
        var report = documents.SingleOrDefault(item => item.Kind == CaseReportArtifactKind.AssessmentReport);
        var observation = report?.IsRecorded == true ? AuditPrimaryReportObservation.Made : report?.Filing switch
        {
            CaseReportArtifactFiling.Stored => AuditPrimaryReportObservation.Made,
            CaseReportArtifactFiling.StorageFailed => AuditPrimaryReportObservation.Failed,
            CaseReportArtifactFiling.NotProduced or null => AuditPrimaryReportObservation.NotMade,
            _ => AuditPrimaryReportObservation.Pending
        };
        string? retainedToken = null;
        if (request.ContinuesSession)
        {
            var workflow = await context.CaseWorkflows.AsNoTracking()
                .SingleOrDefaultAsync(item => item.CaseId == caseId, cancellationToken);
            if (workflow is not null && CaseEditAuthority.CanResume(
                CaseMutationGuard.RetainedHolderKind(workflow.EditLeaseHolderKind), workflow.EditLeaseHolder,
                workflow.EditLeaseExpiresAtUtc, request.Actor, now))
                retainedToken = CaseMutationGuard.RetainedLeaseToken(workflow);
        }
        return new(
            new CreateAuditResult(identity with { AuditReference = auditReference }, auditWorkId, auditReference, IsReplay: true)
                { Intent = intent, Observed = observation, ReplacementDocuments = documents, RetainedSessionToken = retainedToken },
            custodyWorkId);
    }

    /// <summary>The typed Case data and its fields, every column; confirmed values stay confirmed.</summary>
    private static async Task CopyDataAsync(
        PegasusDbContext context,
        Guid sourceWorkId,
        Guid auditWorkId,
        CancellationToken cancellationToken)
    {
        var source = await context.CaseDataSnapshots.AsNoTracking()
            .Include(item => item.Fields)
            .SingleOrDefaultAsync(item => item.WorkId == sourceWorkId, cancellationToken)
            ?? throw new InvalidDataException("The Inspection has no typed Case data to copy.");
        var snapshot = new CaseDataSnapshotEntity
        {
            WorkId = auditWorkId,
            OriginIntakeReceiptId = source.OriginIntakeReceiptId,
            OriginSourceChannel = source.OriginSourceChannel,
            OriginExternalReceiptToken = source.OriginExternalReceiptToken,
            OriginSourceHash = source.OriginSourceHash,
            OriginReceivedAtUtc = source.OriginReceivedAtUtc,
            SourceReaderKey = source.SourceReaderKey,
            SourceReaderVersion = source.SourceReaderVersion,
            ExtractionPolicyKey = source.ExtractionPolicyKey,
            ExtractionPolicyVersion = source.ExtractionPolicyVersion,
            CompletenessPolicyKey = source.CompletenessPolicyKey,
            CompletenessPolicyVersion = source.CompletenessPolicyVersion,
            CompletenessPolicySatisfied = source.CompletenessPolicySatisfied,
            AcceptedAtUtc = source.AcceptedAtUtc,
            ClaimSourceOverrideContactName = source.ClaimSourceOverrideContactName,
            ClaimSourceOverrideContactTelephone = source.ClaimSourceOverrideContactTelephone,
            ClaimSourceOverrideContactEmailAddress = source.ClaimSourceOverrideContactEmailAddress
        };
        foreach (var field in source.Fields)
        {
            snapshot.Fields.Add(new CaseDataFieldEntity
            {
                WorkId = auditWorkId,
                Snapshot = snapshot,
                FieldName = field.FieldName,
                ValueKind = field.ValueKind,
                ValueType = field.ValueType,
                Value = CaseDataFieldValues.NormalizeMileageUnitForCopy(field),
                SourceKind = field.SourceKind,
                SourceIdentity = field.SourceIdentity,
                SourceLabel = field.SourceLabel,
                PolicyKey = field.PolicyKey,
                PolicyVersion = field.PolicyVersion,
                ConfirmedByActor = field.ConfirmedByActor,
                ConfirmedAtUtc = field.ConfirmedAtUtc
            });
        }

        context.CaseDataSnapshots.Add(snapshot);
    }

    /// <summary>
    /// The assessment fields: fee, damage, decisions and report switches
    /// included, except the paths the Audit starts without and third-party
    /// <c>original_report.*</c> facts (which belong to the primary work alone).
    /// </summary>
    private static async Task CopyAssessmentFieldsAsync(
        PegasusDbContext context,
        Guid sourceWorkId,
        Guid auditWorkId,
        IReadOnlySet<string> openedPaths,
        bool skipValuationCommentaryFill,
        CancellationToken cancellationToken)
    {
        var fields = await context.CaseAssessmentFields.AsNoTracking()
            .Where(item => item.WorkId == sourceWorkId)
            .ToListAsync(cancellationToken);
        foreach (var field in fields.Where(item =>
                     !openedPaths.Contains(item.FieldPath)
                     && !AssessmentVocabulary.IsOriginalReportPath(item.FieldPath)))
        {
            if (skipValuationCommentaryFill
                && IsValuationCommentaryFill(field))
            {
                continue;
            }

            context.CaseAssessmentFields.Add(new CaseAssessmentFieldEntity
            {
                WorkId = auditWorkId,
                FieldPath = field.FieldPath,
                Value = field.Value,
                RecordedByKind = field.RecordedByKind,
                RecordedBy = field.RecordedBy,
                RecordedAtUtc = field.RecordedAtUtc
            });
        }

        static bool IsValuationCommentaryFill(CaseAssessmentFieldEntity field) =>
            (field.FieldPath == AssessmentVocabulary.ReportValuationCommentary
                || field.FieldPath == AssessmentVocabulary.ReportValuationCommentaryText)
            && field.RecordedByKind == nameof(ActorKind.Automation)
            && field.RecordedBy == ValuationCommentaryFillPolicy.RecorderId;
    }

    /// <summary>
    /// Every repair specification with its lines, every column: new ids.
    /// The supplementary is not copied (its base version belongs to the
    /// source Case). Specification snapshots are not copied. With
    /// <paramref name="openRepairSpec"/> none of the copies is Current.
    /// </summary>
    private static async Task CopySpecificationsAsync(
        PegasusDbContext context,
        Guid sourceWorkId,
        Guid auditWorkId,
        bool openRepairSpec,
        CancellationToken cancellationToken)
    {
        var specifications = await context.CaseRepairSpecifications.AsNoTracking()
            .Include(item => item.Lines)
            .Where(item => item.WorkId == sourceWorkId)
            .OrderBy(item => item.Version)
            .ToListAsync(cancellationToken);
        var ids = specifications.ToDictionary(item => item.Id, _ => Guid.NewGuid());

        foreach (var source in specifications)
        {
            var copy = new CaseRepairSpecificationEntity
            {
                Id = ids[source.Id],
                WorkId = auditWorkId,
                Version = source.Version,
                State = source.State,
                SourceRoute = source.SourceRoute,
                SourceArtifactReference = source.SourceArtifactReference,
                SourceVersion = source.SourceVersion,
                SourceSha256 = source.SourceSha256,
                CreatedBy = source.CreatedBy,
                CreationOperationKey = source.CreationOperationKey,
                CreatedAtUtc = source.CreatedAtUtc,
                Name = source.Name,
                LabourRate = source.LabourRate,
                RegionalUplift = source.RegionalUplift,
                OtherCosts = source.OtherCosts,
                RateCardId = source.RateCardId,
                RateCardVersion = source.RateCardVersion,
                PartsDiscountPercent = source.PartsDiscountPercent,
                MaterialsDiscountPercent = source.MaterialsDiscountPercent,
                SpecialistDiscountPercent = source.SpecialistDiscountPercent,
                OverallDiscountPercent = source.OverallDiscountPercent,
                LabourVatApplicable = source.LabourVatApplicable,
                PartsVatApplicable = source.PartsVatApplicable,
                MaterialsVatApplicable = source.MaterialsVatApplicable,
                SpecialistVatApplicable = source.SpecialistVatApplicable,
                RepairerVatStatus = source.RepairerVatStatus,
                VatPercent = source.VatPercent,
                IsCurrent = source.IsCurrent && !openRepairSpec,
                AiJobId = source.AiJobId,
                LastOperationKey = source.LastOperationKey,
                // A supplementary names a frozen version, and the Audit copies
                // no versions, so the copy starts with none (v38 P3).
                SupplementaryOfSnapshotId = null,
                SupplementaryReason = null,
                SupplementaryExplainOnReport = false,
                SupplementaryStatement = null,
                // The Audit's copy belongs to the same Glass's estimate
                // (operator, 6 October 2026).
                GlassVehicleId = source.GlassVehicleId,
                GlassEstimateId = source.GlassEstimateId,
                GlassNatCode = source.GlassNatCode,
                GlassPlaceholder = source.GlassPlaceholder,
                GlassRegistration = source.GlassRegistration,
                GlassMileageMiles = source.GlassMileageMiles
            };
            foreach (var line in source.Lines.OrderBy(line => line.Position))
            {
                copy.Lines.Add(new CaseEstimateLineEntity
                {
                    Id = Guid.NewGuid(),
                    WorkId = auditWorkId,
                    RepairSpecificationId = copy.Id,
                    Position = line.Position,
                    LineType = line.LineType,
                    GuideCode = line.GuideCode,
                    Description = line.Description,
                    WorkUnits = line.WorkUnits,
                    PaintWorkUnits = line.PaintWorkUnits,
                    Quantity = line.Quantity,
                    Price = line.Price,
                    Unpriced = line.Unpriced,
                    PartNumber = line.PartNumber,
                    Betterment = line.Betterment,
                    EvidenceLabel = line.EvidenceLabel,
                    Justification = line.Justification,
                    RecordedByKind = line.RecordedByKind,
                    RecordedBy = line.RecordedBy,
                    RecordedAtUtc = line.RecordedAtUtc,
                    Operation = line.Operation,
                    Materials = line.Materials,
                    OriginalValuesJson = line.OriginalValuesJson,
                    SourceDocumentIdentity = line.SourceDocumentIdentity,
                    SourceDocumentVersionId = line.SourceDocumentVersionId,
                    SourceDocumentSha256 = line.SourceDocumentSha256,
                    SourceRowIdentity = line.SourceRowIdentity,
                    AmendedBy = line.AmendedBy,
                    AmendedAtUtc = line.AmendedAtUtc
                });
            }

            context.CaseRepairSpecifications.Add(copy);
        }
    }

    /// <summary>The guide valuation cards, every column, under new ids; returns the id map.</summary>
    private static async Task<IReadOnlyDictionary<Guid, Guid>> CopyValuationsAsync(
        PegasusDbContext context,
        Guid sourceWorkId,
        Guid auditWorkId,
        CancellationToken cancellationToken)
    {
        // The Audit takes the current vehicle's valuations and calculations:
        // the previous vehicle's stay on the Case's own work.
        var valuations = await VehicleRegistrationChanges.CurrentValuations(context, context.CaseValuations)
            .AsNoTracking()
            .Where(item => item.WorkId == sourceWorkId)
            .ToListAsync(cancellationToken);
        var ids = new Dictionary<Guid, Guid>();
        foreach (var source in valuations)
        {
            var copy = new CaseValuationEntity
            {
                Id = Guid.NewGuid(),
                WorkId = auditWorkId,
                Source = source.Source,
                Date = source.Date,
                Time = source.Time,
                GuideMonth = source.GuideMonth,
                Mileage = source.Mileage,
                RetailValue = source.RetailValue,
                TradeValue = source.TradeValue,
                PricedAtFetchId = source.PricedAtFetchId,
                RecordedBy = source.RecordedBy,
                RecordedAtUtc = source.RecordedAtUtc,
                LastEditedBy = source.LastEditedBy,
                LastEditedAtUtc = source.LastEditedAtUtc
            };
            ids.Add(source.Id, copy.Id);
            context.CaseValuations.Add(copy);
        }

        return ids;
    }

    /// <summary>
    /// The applied valuation snapshots under new ids, each re-pointed at its
    /// copied guide card and rehashed exactly as applying a valuation hashes it,
    /// with the calculation rows the copy's reads use.
    /// </summary>
    private static async Task CopyAppliedValuationsAsync(
        PegasusDbContext context,
        Guid caseId,
        Guid sourceWorkId,
        Guid auditWorkId,
        IReadOnlyDictionary<Guid, Guid> guideValuationIds,
        CancellationToken cancellationToken)
    {
        var applied = await VehicleRegistrationChanges
            .CurrentSnapshots(context, context.Set<AppliedValuationSnapshotEntity>().AsNoTracking())
            .Where(item => item.WorkId == sourceWorkId)
            .ToListAsync(cancellationToken);
        foreach (var source in applied)
        {
            var (snapshotJson, snapshotHash, snapshot) = EfValuationStore.RepointAppliedSnapshot(
                source,
                caseId,
                guideValuationIds);
            var copyId = Guid.NewGuid();
            EfValuationStore.AddCalculationRows(context, copyId, snapshot);
            context.Set<AppliedValuationSnapshotEntity>().Add(new AppliedValuationSnapshotEntity
            {
                Id = copyId,
                WorkId = auditWorkId,
                SnapshotJson = snapshotJson,
                CalculationPolicyVersion = source.CalculationPolicyVersion,
                GeneratedByKind = source.GeneratedByKind,
                GeneratedBySubjectId = source.GeneratedBySubjectId,
                SnapshotHash = snapshotHash,
                AcceptedEngineerValue = source.AcceptedEngineerValue,
                AcceptedBy = source.AcceptedBy,
                AcceptedAtUtc = source.AcceptedAtUtc,
                Reason = source.Reason,
                PolicyVersion = source.PolicyVersion
            });
        }
    }

    /// <summary>The report wording blocks, every column, under new ids.</summary>
    private static async Task CopyReportWordingsAsync(
        PegasusDbContext context,
        Guid sourceWorkId,
        Guid auditWorkId,
        CancellationToken cancellationToken)
    {
        var wordings = await context.CaseReportWordings.AsNoTracking()
            .Where(item => item.WorkId == sourceWorkId)
            .ToListAsync(cancellationToken);
        foreach (var source in wordings)
        {
            context.CaseReportWordings.Add(new CaseReportWordingEntity
            {
                Id = Guid.NewGuid(),
                WorkId = auditWorkId,
                BlockKey = source.BlockKey,
                Title = source.Title,
                Text = source.Text,
                Order = source.Order,
                Included = source.Included,
                Manual = source.Manual,
                UpdatedBy = source.UpdatedBy,
                UpdatedAtUtc = source.UpdatedAtUtc
            });
        }
    }

    private static async Task<string> ActorNameAsync(PegasusDbContext context, ActionActor actor, CancellationToken cancellationToken)
    {
        if (actor.Kind == ActorKind.Staff && Guid.TryParse(actor.SubjectId, out var staffId))
        {
            var name = await context.Users.AsNoTracking()
                .Where(user => user.Id == staffId)
                .Select(user => user.UserName)
                .FirstOrDefaultAsync(cancellationToken);
            if (!string.IsNullOrWhiteSpace(name))
            {
                return name;
            }
        }

        return actor.SubjectId;
    }

    /// <summary>One Audit per Case, so one <c>a.</c> folder custody operation per Case.</summary>
    private static string CustodyOperationKey(Guid caseId) =>
        string.Create(CultureInfo.InvariantCulture, $"audit-reference-custody:{caseId:N}");

    private static string Fingerprint(CreateAuditRequest request, string auditReference)
    {
        var material = string.Create(CultureInfo.InvariantCulture,
            $"create_audit|{request.CaseId:D}|{request.ExpectedVersion}|{request.Actor.Kind}|{request.Actor.SubjectId}|{auditReference}");
        if (request.ContinuesSession || request.RendersReplacement || request.ConfirmsReplacement || request.ConfirmedReplacement is not null)
            material += string.Create(CultureInfo.InvariantCulture,
                $"|{request.ContinuesSession}|{request.RendersReplacement}|{request.ConfirmsReplacement}|{request.ConfirmedReplacement:D}");
        return CaseOperationReplay.Hash(material);
    }
}
