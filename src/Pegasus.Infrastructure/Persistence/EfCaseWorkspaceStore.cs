using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Reports;
using Pegasus.Core.Tasks;
using Pegasus.Core.Vehicle;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The one transaction behind one Case edit — the one Save (23 September
/// 2026). Case facts, assessment fields, the damage impacts, the repair
/// specification the editor shows, the guide cards, an applied valuation and
/// the sign-off Engineer are
/// written together inside a single transaction that commits once, under the
/// Case's workflow lock, so a Case save either records the whole authorized
/// snapshot or none of it. It owns that transaction outright: it never calls the case-data,
/// assessment, estimate or valuation stores' commands, because each of those
/// owns a transaction of its own and composing them would make a partial
/// write possible again. It writes through their transaction-local routines.
/// </summary>
public sealed class EfCaseWorkspaceStore(
    IDbContextFactory<PegasusDbContext> contextFactory,
    TimeProvider timeProvider,
    IEnumerable<IPrincipalCaseMatchPolicy>? caseMatchPolicies = null) : ICaseWorkspaceStore
{
    internal const string EventType = "case_workspace_saved";

    public async Task<long?> FindSaveAsync(Guid caseId, string operationKey, ActionActor actor, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, caseId, cancellationToken);
        return await context.CaseWorkflowEvents.AsNoTracking()
            .Where(item => item.CaseId == caseId && item.OperationKey == operationKey
                && item.EventType == EventType && item.ActorKind == nameof(ActorKind.Staff)
                && item.ActorSubjectId == actor.SubjectId)
            .Select(item => (long?)item.AfterVersion).SingleOrDefaultAsync(cancellationToken);
    }


    /// <summary>
    /// The row staff picked from the Mileage source list, or null when the
    /// save is no pick: no line posted (Custom, or no list), or the line the
    /// work's figure already stands on, directly or through a re-read of its
    /// document with the same figure and unit. A line that is not this work's, or no
    /// longer listed (withdrawn, re-read, an older estimate, a read folded
    /// into its document's line), refuses the save as a changed Case; it is
    /// never saved as Custom. Judged against the very lines the list shows,
    /// read inside the save's transaction.
    /// </summary>
    private static async Task<WorkMileageCandidateEntity?> MileagePickAsync(
        PegasusDbContext context,
        SaveCaseWorkspaceRequest request,
        long currentVersion,
        Guid workId,
        string? registration,
        CancellationToken cancellationToken)
    {
        if (request.MileageSourceId is not { } sourceId)
        {
            return null;
        }

        var ledger = await WorkMileageLedger.LoadAsync(context, workId, cancellationToken);
        // The list posts its selected line with every save, so a page opened
        // before a re-read of the document still names the read it saw. A
        // posted line that resolves (a re-read with the same figure and unit)
        // to the line the box stands on is no change, like the current line.
        var standing = WorkMileageSources.Standing(ledger);
        if (sourceId == standing || (standing is not null && ledger.ResolvePickedSource(sourceId)?.Id == standing))
        {
            return null;
        }

        var lines = await WorkMileageSources.ReadAsync(context, ledger, registration, cancellationToken);
        return lines.Exists(line => line.CandidateId == sourceId)
            && ledger.Candidates.Find(item => item.Id == sourceId) is { } row
            ? row
            : throw new CaseVersionConflictException(request.CaseId, request.ExpectedVersion, currentVersion);
    }

    /// <summary>A picked row's figure and unit as the Case's boxes hold them; unitless is miles.</summary>
    private static (long Value, string Unit) PickedFigure(WorkMileageCandidateEntity row) =>
        (row.Value!.Value,
            Enum.TryParse<VehicleMileageUnit>(row.Unit, out var unit) && unit == VehicleMileageUnit.Kilometres
                ? "kilometres"
                : "miles");

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Clears the previous vehicle's assessment facts, guide cards and Experian
    /// pre-selection. A card is blanked, not deleted: its row and source remain.
    /// Market research, an Engineer's Value row and an applied calculation stay
    /// as they were; <see cref="VehicleRegistrationChanges"/> keeps every one
    /// of them from being read as the new vehicle's.
    /// </summary>
    private static async Task<Dictionary<string, string?>> ClearPreviousVehicleAsync(
        PegasusDbContext context,
        CaseDataSnapshotEntity snapshot,
        List<CaseAssessmentFieldEntity> assessmentFields,
        ActionActor actor,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var clears = CaseWorkspacePolicy.RegistrationChangeClears;
        // What was held, for the save's permanent record.
        var held = assessmentFields
            .Where(item => clears.Contains(item.FieldPath))
            .ToDictionary(item => item.FieldPath, item => (string?)item.Value, StringComparer.Ordinal);
        context.CaseAssessmentFields.RemoveRange(assessmentFields.Where(item => clears.Contains(item.FieldPath)));
        assessmentFields.RemoveAll(item => clears.Contains(item.FieldPath));
        snapshot.Work.HistoryCheckPreviousTotalLoss = false;

        // A market research record always carries its retail value, so it is
        // not blanked.
        var kept = new[]
        {
            nameof(ValuationSource.EngineersValue),
            nameof(ValuationSource.AiMarketResearch),
            nameof(ValuationSource.ManualMarketResearch)
        };
        var cards = await context.CaseValuations
            .Where(item => item.WorkId == snapshot.WorkId && !kept.Contains(item.Source))
            .ToListAsync(cancellationToken);
        foreach (var card in cards)
        {
            card.GuideMonth = null;
            card.Mileage = null;
            card.RetailValue = null;
            card.TradeValue = null;
            card.PricedAtFetchId = null;
            card.LastEditedBy = actor.SubjectId;
            card.LastEditedAtUtc = now;
        }

        return held;
    }

    /// <summary>
    /// What a registration change's save changed besides the change itself:
    /// the registration and what the change cleared have their own line.
    /// </summary>
    private static IReadOnlyList<string> OtherThanTheChange(
        CaseEditableData before,
        CaseEditableData after,
        Dictionary<string, object?> beforeFields,
        Dictionary<string, object?> afterFields,
        bool estimateChanged,
        int imagesPrepared,
        bool wordingChanged)
    {
        Dictionary<string, object?> Kept(Dictionary<string, object?> fields) => fields
            .Where(item => !CaseWorkspacePolicy.RegistrationChangeClears.Contains(item.Key))
            .ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
        return CaseWorkspaceChangeSummary.Parts(
            before with
            {
                VehicleRegistration = after.VehicleRegistration,
                // The change cleared them: what the call sent is a new value.
                VehicleMake = null,
                VehicleModel = null,
                VehicleYear = null
            },
            after,
            Kept(beforeFields),
            Kept(afterFields),
            estimateChanged,
            imagesPrepared,
            wordingChanged);
    }

    public Task<SaveCaseWorkspaceResult> SaveAsync(
        SaveCaseWorkspaceRequest request,
        CancellationToken cancellationToken,
        IReadOnlyList<SignOffEngineerProfile>? signOffProfiles = null) =>
        StoreConcurrencyRetry.ExecuteAsync(
            token => SaveOnceAsync(request, signOffProfiles, token),
            cancellationToken);

    private async Task<SaveCaseWorkspaceResult> SaveOnceAsync(
        SaveCaseWorkspaceRequest request,
        IReadOnlyList<SignOffEngineerProfile>? signOffProfiles,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        request = CaseWorkspacePolicy.ValidateAndNormalize(request);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        // The same lock every claim, heartbeat and lifecycle write takes, and
        // taken before the replay probe, so a second save under one operation
        // key waits for the first and replays it.
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, request.CaseId, cancellationToken);

        var requestHash = RequestHash(request);
        if (await CaseOperationReplay.FindAsync(
                context,
                request.CaseId,
                request.OperationKey,
                requestHash,
                cancellationToken))
        {
            // A replay has read neither the configuration nor the work yet.
            var replayWorkId = await CaseWorkScope.ResolveIdAsync(context, request.CaseId, request.Work, cancellationToken);
            var replayConfiguration = await EfWorkflowConfigurationStore.ReadAsync(context, cancellationToken);
            var replayed = await ProjectAsync(
                context,
                request.CaseId,
                replayWorkId,
                replayConfiguration,
                await ReplayedEstimateIdAsync(context, request.CaseId, request.OperationKey, cancellationToken),
                wasReplay: true,
                cancellationToken);
            return request.ContinuesSession
                ? replayed with { SessionLease = await RetainedSessionLeaseAsync(context, request, cancellationToken) }
                : replayed;
        }

        var workflow = await context.CaseWorkflows
            .Include(item => item.DueWork)
            .Include(item => item.Case)
            .ThenInclude(item => item.Principal)
            .SingleOrDefaultAsync(item => item.CaseId == request.CaseId, cancellationToken)
            ?? throw new KeyNotFoundException($"Case '{request.CaseId}' was not found.");

        var now = UtcNow();
        CaseMutationGuard.RequireLease(workflow, request.Actor, request.EditLeaseToken, now);
        CaseMutationGuard.RequireWriteVersion(workflow, request.Actor, request.ExpectedVersion);
        CaseMutationGuard.RequireMutable(workflow);
        // Read the persisted configuration under the same transaction as the
        // guarded Case so the readiness written below is never based on a
        // configuration snapshot from before this edit began.
        var configuration = await EfWorkflowConfigurationStore.ReadAsync(
            context,
            cancellationToken);
        if (!Enum.TryParse<CaseLifecycleState>(workflow.State, out var state)
            || !AssessmentPolicy.IsWritableState(state))
        {
            throw new InvalidOperationException(
                "The Case cannot be saved in its current state.");
        }

        // The save writes the work the request names, resolved after the
        // guards: Create audit takes the same workflow lock and bumps the
        // version, so a save prepared against the Inspection is refused as
        // stale. Matching, the accepted deadline, due work, the completeness
        // gate and the state switch are the Case's and move only while the
        // Case has no Audit (decision M): an edit of the Inspection from its
        // view once the Audit exists moves none of them, since the Case's
        // state is the Audit's (operator, 2 October 2026).
        var currentWorkId = await CaseWorkScope.CurrentIdAsync(context, request.CaseId, cancellationToken);
        var workId = request.Work == CaseWorkSelector.Primary ? request.CaseId : currentWorkId;
        AssessmentPolicy.RefuseOriginalReportPaths(CaseWorkspacePolicy.AssessmentFields(request).Keys);
        // A marked report's values are the report's own, whichever work the
        // save writes.
        var originalReport = request.OriginalReport is { } submittedOriginal
            ? await OriginalReportValueStore.ForSaveAsync(
                context, workflow.Case, submittedOriginal.OccurrenceId, cancellationToken)
            : null;
        var movesCase = currentWorkId == request.CaseId;
        var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: true)
            .SingleOrDefaultAsync(item => item.WorkId == workId, cancellationToken)
            ?? throw new InvalidDataException(
                "The accepted case has no typed data snapshot for its current work.");

        var dueWorkVersionBeforeSave = workflow.DueWork?.Version;
        var beforeData = CaseDataFieldWriter.ReadEditable(snapshot) with
        {
            DueBy = CaseDuePolicy.Resolve(
                workflow.DueWork?.DueBy,
                snapshot.Work.Case.AcceptedInspectionDeadline),
            ReceivedDate = CaseDataPolicy.ReceivedDate(
                snapshot.Work.Case.CorrectedReceivedAtUtc ?? snapshot.OriginReceivedAtUtc,
                snapshot.Work.Case.CreatedAtUtc)
        };
        var beforeReportData = EffectiveReportData(snapshot.Fields) with
        {
            ReceivedDate = beforeData.ReceivedDate
        };
        var registrationBefore = CaseDataFieldWriter.Registration(snapshot);
        var beforeMileageField = CaseDataFieldValues.CurrentField(
            snapshot.Fields,
            CaseDataFieldNames.VehicleMileage);
        // Read before the save rewrites the row in place.
        var beforeMileageOrigin = beforeMileageField is null
            ? null
            : EfCaseDataStore.Source(beforeMileageField);
        var beforeCompleteness = Completeness(snapshot);
        // The Mileage source list's line, judged against the work's ledger as
        // it stands before this save (the list the page showed).
        var mileagePick = await MileagePickAsync(context, request, workflow.Version, workId, registrationBefore, cancellationToken);
        var data = CaseDataPolicy.Normalize(
            CaseWorkspacePolicy.Overlay(beforeData, request));
        // What the caller sent, before a fill the system made since its version
        // is kept in its place: a change to another registration keeps only
        // these, never the previous vehicle's fill.
        var sent = data;
        if (request.ExpectedVersion < workflow.Version && workId == currentWorkId)
        {
            // System work filled the work since the page read it: a box the
            // page showed empty (or still showing an extracted value the lookup
            // replaced) before the fill is not one staff edited.
            var (filledNames, replacedInspectionDate, replacedValues) = await EfVehicleLookupWorkStore.FilledCaseDataSinceAsync(
                context, request.CaseId, request.ExpectedVersion, snapshot.Fields, cancellationToken);
            var submittedMileage = data.VehicleMileage;
            var submittedUnit = data.VehicleMileageUnit;
            data = CaseWorkspacePolicy.KeepSystemCaseDataFills(data, beforeData, filledNames, replacedValues);
            if (request.MileageTyped)
            {
                data = data with { VehicleMileage = submittedMileage, VehicleMileageUnit = submittedUnit };
            }
            if (filledNames.Contains(CaseDataFieldNames.InspectionDate))
            {
                data = data with
                {
                    InspectionDate = CaseWorkspacePolicy.KeepFilledInspectionDate(
                        request.CaseId,
                        request.ExpectedVersion,
                        workflow.Version,
                        data.InspectionDate,
                        beforeData.InspectionDate,
                        replacedInspectionDate)
                };
            }
        }
        if (!request.MileageTyped && request.MileageUnchangedSinceOpen)
        {
            data = data with { VehicleMileage = beforeData.VehicleMileage, VehicleMileageUnit = beforeData.VehicleMileageUnit };
        }
        // A registration change clears what described the previous vehicle, and
        // only when the save says the person accepted that. Nothing the same
        // save posts puts a cleared value back.
        var registrationChanged = CaseWorkspacePolicy.ChangesRegistration(
            beforeData.VehicleRegistration, data.VehicleRegistration);
        if (registrationChanged)
        {
            if (!request.ClearVehicleData)
            {
                throw new RegistrationChangeNotConfirmedException();
            }
            // What the call sent for the new vehicle stays; what the Case held does not.
            data = data with
            {
                VehicleMake = request.VehicleValuesSent.HasFlag(CaseVehicleValues.Make) ? sent.VehicleMake : null,
                VehicleModel = request.VehicleValuesSent.HasFlag(CaseVehicleValues.Model) ? sent.VehicleModel : null,
                VehicleYear = request.VehicleValuesSent.HasFlag(CaseVehicleValues.Year) ? sent.VehicleYear : null
            };
        }
        // A pick takes the figure and unit from the picked row, never from the
        // posted box, unless the box was typed to another figure (Custom).
        if (mileagePick is not null)
        {
            var (pickedValue, pickedUnit) = PickedFigure(mileagePick);
            if (request.MileageTyped
                && (data.VehicleMileage != pickedValue
                    || !CaseOdometer.TryParseUnit(data.VehicleMileageUnit, out var typedUnit)
                    || !CaseOdometer.TryParseUnit(pickedUnit, out var rowUnit)
                    || !WorkMileagePolicy.SameUnit(
                        typedUnit == CaseOdometerUnit.Kilometres ? VehicleMileageUnit.Kilometres : VehicleMileageUnit.Miles,
                        rowUnit == CaseOdometerUnit.Kilometres ? VehicleMileageUnit.Kilometres : VehicleMileageUnit.Miles)))
            {
                mileagePick = null;
            }
            else
            {
                data = data with { VehicleMileage = pickedValue, VehicleMileageUnit = pickedUnit };
            }
        }
        // The Received date is the Case's, not a work's: either work's own save
        // sets it, except the Inspection's once the Audit exists, whose view
        // only reads it.
        if (workId != currentWorkId)
        {
            data = data with { ReceivedDate = beforeData.ReceivedDate };
        }
        else if (data.ReceivedDate is { } received && received != beforeData.ReceivedDate)
        {
            snapshot.Work.Case.CorrectedReceivedAtUtc = CaseDataPolicy.CorrectedReceivedAt(
                received, snapshot.OriginReceivedAtUtc, snapshot.Work.Case.CreatedAtUtc);
        }
        if (data.ClaimSourceId != beforeData.ClaimSourceId)
        {
            await ClaimSourceChoice.RequireActiveAsync(context, data.ClaimSourceId, cancellationToken);
        }
        var staffMileageEdited = request.MileageTyped || mileagePick is not null
            || data.VehicleMileage != beforeData.VehicleMileage
            || (data.VehicleMileage is not null && data.VehicleMileageUnit != beforeData.VehicleMileageUnit);
        if (data != beforeData || staffMileageEdited)
        {
            // The previous vehicle's identity goes first, so a make, model or
            // year the call sent is written as the new vehicle's.
            if (registrationChanged)
            {
                CaseDataFieldWriter.RemovePreviousVehicleIdentity(context, snapshot);
            }
            CaseDataFieldWriter.ApplyEditableData(context, snapshot, data, request.Actor, now,
                staffMileageEdited && mileagePick is null, mileagePick);
            if (staffMileageEdited)
            {
                await WorkMileageLedger.RecordStaffActionAsync(context, snapshot, request.Actor, request.OperationKey, now,
                    cancellationToken, pickedCandidateId: mileagePick?.Id);
            }
            if (movesCase)
            {
                CaseMatchIndexProjector.Apply(
                    context,
                    await context.CaseMatchIndex.SingleOrDefaultAsync(
                        item => item.CaseId == request.CaseId,
                        cancellationToken),
                    CaseMatchIndexProjector.Project(
                        snapshot.Work.Case,
                        snapshot.Fields,
                        caseMatchPolicies ?? [],
                        now));
            }
        }
        // An Audit's Inspection date follows its first report's date when
        // staff correct it, never over a date staff set, this save's included.
        if (originalReport is { HoldsDetails: true }
            && request.OriginalReport?.Values
                .GetValueOrDefault(AssessmentVocabulary.OriginalReportDate) is { } correctedDate
            && await OriginalReportValueStore.FillInspectionDateFromAsync(
                context, workflow.Case, originalReport.OccurrenceId, correctedDate, cancellationToken) is { } dated)
        {
            if (workId == request.CaseId)
            {
                data = data with
                {
                    InspectionDate = DateOnly.ParseExact(dated.After, "yyyy-MM-dd", CultureInfo.InvariantCulture)
                };
            }
            else
            {
                await EfCaseReportGenerationStore.MarkWorkStaleAsync(
                    context,
                    request.CaseId,
                    request.CaseId,
                    CaseReportStaleReasons.AssessmentFactsChanged,
                    now,
                    cancellationToken);
            }
        }
        var afterReportData = EffectiveReportData(snapshot.Fields) with
        {
            ReceivedDate = data.ReceivedDate
        };

        if (movesCase && request.Inspection is not null)
        {
            snapshot.Work.Case.AcceptedInspectionDeadline = data.InspectionDeadline;
        }

        var dueByChanged = movesCase && request.Overview is not null && data.DueBy != beforeData.DueBy;

        var assessmentFields = await context.CaseAssessmentFields
            .Where(item => item.WorkId == workId)
            .ToListAsync(cancellationToken);
        var requestedFields = CaseWorkspacePolicy.AssessmentFields(request);
        var clearedValues = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (registrationChanged)
        {
            clearedValues = await ClearPreviousVehicleAsync(
                context, snapshot, assessmentFields, request.Actor, now, cancellationToken);
            VehicleRegistrationChanges.Record(
                context, request.CaseId, workId, request.Actor, request.OperationKey,
                beforeData.VehicleRegistration!, data.VehicleRegistration, now);
            requestedFields = requestedFields
                .Where(item => !CaseWorkspacePolicy.RegistrationChangeClears.Contains(item.Key))
                .ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
        }
        var beforeAssessment = assessmentFields.ToDictionary(
            item => item.FieldPath, item => (string?)item.Value, StringComparer.Ordinal);
        await WorkMileageWriter.WithdrawOldRegistrationAsync(context, snapshot, registrationBefore, now, cancellationToken);
        await WorkMileageRejudge.AfterRegistrationCorrectionAsync(context, snapshot, registrationBefore, now, cancellationToken);
        var removedLookupFacts = await CaseDataFieldWriter.RemoveLookupFactsOnRegistrationChangeAsync(
            context, snapshot, registrationBefore, cancellationToken);
        assessmentFields.RemoveAll(item => removedLookupFacts.Contains(item));
        foreach (var fact in removedLookupFacts)
        {
            clearedValues.TryAdd(fact.FieldPath, fact.Value);
        }
        if (request.ExpectedVersion < workflow.Version && workId == currentWorkId)
        {
            // System work moved the version under this lease: a lookup that
            // filled the work since the page read it keeps what it filled.
            requestedFields = CaseWorkspacePolicy.KeepSystemFills(
                request.CaseId,
                request.ExpectedVersion,
                workflow.Version,
                requestedFields,
                await EfVehicleLookupWorkStore.FilledSinceAsync(
                    context, request.CaseId, request.ExpectedVersion, cancellationToken),
                assessmentFields.ToDictionary(
                    item => item.FieldPath, item => (string?)item.Value, StringComparer.Ordinal));
        }
        CaseValuationEntity? postedGuide = null;
        // Guide cards and a calculation posted with a registration change are
        // the previous vehicle's: neither is recorded.
        var postedValuation = registrationChanged ? null : request.Valuation;
        if (postedValuation is { Adoption: { } chosen } chosenValuation)
        {
            // The report's Retail and Trade follow the guide card the
            // calculation is chosen against (operator, 8 October 2026).
            var withReportValues = new Dictionary<string, string?>(requestedFields, StringComparer.Ordinal);
            var reportValues = await EfValuationStore.ReportValuesAsync(
                context, workId, chosen, chosenValuation.GuideEntries ?? [], cancellationToken);
            postedGuide = reportValues.PostedGuide;
            foreach (var (path, value) in reportValues.Values)
            {
                withReportValues[path] = value;
            }
            requestedFields = withReportValues;
        }
        var (fieldsToWrite, merged) = AssessmentWriteSet.Build(requestedFields, assessmentFields);
        var salvageBefore = SalvageMatrixFillWriter.Before(assessmentFields);
        var (beforeFields, afterFields) = AssessmentWriteSet.Apply(
            context,
            workId,
            assessmentFields,
            fieldsToWrite,
            request.Actor,
            now);
        if (originalReport is not null)
        {
            var (reportBefore, reportAfter) = await OriginalReportValueStore.SaveAsync(
                context,
                request.CaseId,
                originalReport,
                request.OriginalReport!.Values,
                workId == request.CaseId ? assessmentFields : null,
                request.Actor,
                now,
                cancellationToken);
            foreach (var (path, value) in reportBefore)
            {
                beforeFields[path] = value;
            }
            foreach (var (path, value) in reportAfter)
            {
                afterFields[path] = value;
            }
        }
        // The values the change cleared stay in this save's before and after:
        // the History line names the change alone, and the permanent record
        // keeps what the previous vehicle held.
        foreach (var (path, value) in clearedValues)
        {
            beforeFields[path] = value;
            afterFields.TryAdd(path, null);
        }
        var afterAssessment = merged.ToDictionary(
            item => item.Key,
            item => (string?)item.Value,
            StringComparer.Ordinal);
        var afterMileageField = CaseDataFieldValues.CurrentField(
            snapshot.Fields,
            CaseDataFieldNames.VehicleMileage);
        var beforeMileageSource = CaseVehicleMileageSourcePolicy.Resolve(
            beforeMileageOrigin?.Kind,
            beforeMileageOrigin is not null,
            beforeMileageOrigin?.PolicyKey);
        var afterMileageSource = CaseVehicleMileageSourcePolicy.Resolve(
            afterMileageField is null
                ? null
                : EfCaseDataStore.ParseSourceKind(afterMileageField.SourceKind),
            afterMileageField is not null,
            afterMileageField?.PolicyKey);

        IReadOnlyList<CaseAssetPreparation>? beforePreparedImages = null;
        IReadOnlyList<CaseAssetPreparation>? preparedImages = null;
        if (request.ImagePreparation is { Edits: { Count: > 0 } preparationEdits })
        {
            // This is deliberately the preparation store's transaction-local
            // routine, rather than its public command. The workspace owns the
            // transaction, the single Case version increment and
            // the single history entry for all of the submitted changes.
            beforePreparedImages = await EfCaseAssetPreparationStore.LoadCurrentAsync(
                context, request.CaseId, cancellationToken);
            preparedImages = await EfCaseAssetPreparationStore.PrepareSaveAsync(
                context,
                workflow,
                new SaveCaseAssetPreparationRequest(
                    request.CaseId,
                    request.ExpectedVersion,
                    request.Actor,
                    request.OperationKey,
                    request.Reason,
                    request.EditLeaseToken,
                    preparationEdits),
                now,
                cancellationToken);
        }

        var wordingChanged = request.ReportWording is { } wording
            && await SaveReportWordingAsync(
                context, request, workId, wording.Blocks ?? [], now, cancellationToken);

        // The repair specification the editor shows is written by the
        // estimate store's own editor routine, under this transaction's one
        // version, workflow event and history line. One the operator left as
        // it was is not rewritten.
        var estimateEdit = request.Estimate is { } estimateSection
            ? await EfRepairSpecificationStore.ApplyEditAsync(
                context,
                workId,
                estimateSection.ToSaveEstimateRequest(request),
                now,
                leaveUnchanged: true,
                cancellationToken)
            : null;
        var estimate = estimateEdit is { Changed: true } ? estimateEdit.Entity : null;

        // The guide source cards are recorded by this save (23 September
        // 2026), and a calculation the operator changed is recorded against
        // the basis card as the save leaves it: the valuation store's
        // transaction-local writers, under this transaction's one version,
        // workflow event and history line. The Engineer's Value box is an
        // ordinary field, and Retail and Trade follow the basis card; both
        // were written above with the rest.
        var guideEntries = postedValuation is { } valuationSection
            ? await EfValuationStore.RecordGuideEntriesAsync(
                context,
                workflow,
                workId,
                request.Actor,
                request.OperationKey,
                valuationSection.GuideEntries ?? [],
                now,
                cancellationToken)
            : null;
        var adoptionOutcome = postedValuation?.Adoption is { } adoption
            ? await EfValuationStore.AdoptAsync(
                context,
                workflow,
                workId,
                request.Actor,
                request.OperationKey,
                adoption,
                guideEntries?.Written ?? [],
                postedGuide,
                string.Equals(
                    CaseDataFieldValues.Accepted(snapshot.Fields, CaseDataFieldNames.VatStatus),
                    "true",
                    StringComparison.Ordinal),
                afterAssessment.GetValueOrDefault(AssessmentVocabulary.ValueEngineer),
                CaseMileageInMiles(snapshot.Fields),
                checked(workflow.Version + 1),
                now,
                cancellationToken)
            : null;
        ValuationCommentaryFillWriter.RecordClearedTextIfNeeded(
            assessmentFields,
            beforeAssessment,
            afterAssessment,
            now);
        var adopted = adoptionOutcome?.Valuation;
        if (adoptionOutcome is not null
            || !string.Equals(
                beforeAssessment.GetValueOrDefault(AssessmentVocabulary.ValueEngineer),
                afterAssessment.GetValueOrDefault(AssessmentVocabulary.ValueEngineer),
                StringComparison.Ordinal))
        {
            await ValuationCommentaryFillWriter.ReconcileAsync(
                context,
                workId,
                assessmentFields,
                adoptionOutcome is { } outcome
                    ? (outcome.BasisSource, outcome.Valuation.Calculation.PriorTotalLossPercentage)
                    : null,
                beforeAssessment,
                beforeFields,
                afterFields,
                afterAssessment,
                now,
                cancellationToken);
        }
        SalvageMatrixFillWriter.Reconcile(
            context,
            workId,
            assessmentFields,
            workflow.Case.Principal.SalvageMatrixJson,
            salvageBefore,
            beforeFields,
            afterFields,
            afterAssessment,
            now);

        var signOffEngineerProfiles = signOffProfiles
            ?? await EfStaffAccountQueries.ListSignOffEngineersAsync(context, cancellationToken);
        var beforeSignOffEngineerId = CaseSignOffEngineerResolver.Resolve(
            workflow.SignOffEngineerId,
            workflow.AssignedEngineerId,
            signOffEngineerProfiles)?.StaffId;
        if (request.Report is { } submittedReport)
        {
            workflow.SignOffEngineerId = CaseSignOffEngineerResolver.Recorded(
                workflow.SignOffEngineerId,
                beforeSignOffEngineerId,
                submittedReport.SignOffEngineerId);
        }

        // A saved required instruction item clears its blocker at once: the
        // instruction is complete as soon as the Case's data answers every
        // required item.
        if (movesCase)
        {
            CaseInstructionCompleteness.CompleteIfPresent(snapshot);
        }

        // Readiness is decided from the row that was just written, never from
        // anything the caller claimed. A save moves a Case on from Not ready
        // and never back to it.
        var afterCompleteness = Completeness(snapshot);
        CaseReadinessEvaluation? readiness = null;
        if (movesCase
            && workflow.AssignedEngineerId is null
            && state == CaseLifecycleState.NotReady)
        {
            readiness = await CaseInstructionCompleteness.ApplyReadinessAsync(
                context, workflow, snapshot, now, cancellationToken, staffSave: true);
            if (workflow.State == nameof(CaseLifecycleState.NotReady))
            {
                await CaseDueWorkScheduler.ScheduleAsync(
                    context,
                    workflow,
                    snapshot.Work.Case.AcceptedInspectionDeadline,
                    now,
                    cancellationToken);
            }
        }

        if (dueByChanged)
        {
            CaseDueWorkScheduler.ApplyStaffDueBy(
                context,
                workflow,
                data.DueBy,
                snapshot.Work.Case.AcceptedInspectionDeadline,
                dueWorkVersionBeforeSave);
        }
        else if (movesCase)
        {
            CaseDueWorkScheduler.ProjectDueBy(
                context,
                workflow,
                snapshot.Work.Case.AcceptedInspectionDeadline,
                dueWorkVersionBeforeSave);
        }

        // One note per save session, read
        // before the version moves. Only a session save can carry one on; any
        // other save (an Automation write) keeps its own line and reads nothing.
        // A registration change keeps a History line of its own.
        var session = request.ContinuesSession && !registrationChanged
            ? await ContinuedSessionAsync(
                context,
                request.CaseId,
                workflow.Version,
                request.Actor,
                cancellationToken)
            : null;
        var beforeVersion = workflow.Version;
        // A session save keeps its lease and takes the next token here, inside
        // the one transaction, so the page claims nothing after it.
        var sessionLease = CaseMutationGuard.CompleteSessionWrite(workflow, request.ContinuesSession, now);
        var afterJson = JsonSerializer.Serialize(
            new
            {
                Data = data,
                Completeness = afterCompleteness,
                Fields = afterFields,
                EstimateLines = estimateEdit?.AfterLines,
                Estimate = estimate is null
                    ? null
                    : new { estimate.Id, estimate.Version, estimate.Name },
                ImagePreparation = preparedImages,
                Valuations = guideEntries?.Recorded,
                AppliedValuation = adopted,
                OriginalReport = originalReport?.OccurrenceId
            },
            JsonOptions);
        var changed = CaseWorkspaceChangeSummary.Parts(
            beforeData,
            data,
            beforeFields,
            afterFields,
            estimateChanged: estimate is not null,
            imagesPrepared: preparedImages?.Count ?? 0,
            wordingChanged,
            guideEntries?.Recorded,
            valuationAdopted: adopted is not null);
        // A save that carries its session on writes the session's line and the
        // version the session opened at, so the Case's timeline shows the
        // session once (EfCaseQueryStore.TimelineRows); its action history
        // keeps this save's own account.
        CaseMutationHistory.Add(
            context,
            workflow,
            request.Actor,
            request.OperationKey,
            registrationChanged
                ? CaseWorkspaceChangeSummary.RegistrationChanged(
                    beforeData.VehicleRegistration!,
                    data.VehicleRegistration,
                    request.Reason,
                    OtherThanTheChange(beforeData, data, beforeFields, afterFields, estimate is not null,
                        preparedImages?.Count ?? 0, wordingChanged))
                : CaseWorkspaceChangeSummary.Summarise(changed, request.Reason),
            EventType,
            requestHash,
            session?.OpenedAtVersion ?? beforeVersion,
            workflow.Version,
            JsonSerializer.Serialize(
                new
                {
                    Data = beforeData,
                    Completeness = beforeCompleteness,
                    Fields = beforeFields,
                    EstimateLines = estimateEdit?.BeforeLines
                },
                JsonOptions),
            afterJson,
            $"{CaseWorkspacePolicy.PolicyKey}/v{CaseWorkspacePolicy.PolicyVersion}",
            now,
            session is null
                ? null
                : CaseWorkspaceChangeSummary.ExtendSession(
                    session.Line,
                    changed,
                    request.Reason,
                    beforeData.ClaimSourceName));
        await EfVehicleLookupWorkStore.RecordEstimateDispositionAsync(
            context,
            workflow,
            beforeMileageOrigin,
            afterMileageField,
            request.Actor,
            beforeVersion,
            now,
            cancellationToken);
        var freshness = CaseReportFreshness.ClassifyWorkspace(
            beforeReportData,
            afterReportData,
            wordingChanged,
            beforeAssessment,
            afterAssessment,
            beforeSignOffEngineerId,
            CaseSignOffEngineerResolver.Resolve(
                workflow.SignOffEngineerId,
                workflow.AssignedEngineerId,
                signOffEngineerProfiles)?.StaffId,
            beforePreparedImages,
            preparedImages,
            beforeMileageSource,
            afterMileageSource);
        // The report is marked stale once per save, by the first rule that
        // finds it stale: the workspace's own, then the specification's (an
        // edit of the current one changes the breakdown a report pinned),
        // then the valuation's. Only the edited work's report moves, never
        // the other work's (operator, 2 October 2026); the Received date
        // below is the one value that is the Case's.
        if (freshness.IsStale)
        {
            await EfCaseReportGenerationStore.MarkWorkStaleAsync(
                context,
                request.CaseId,
                workId,
                freshness.ReasonCode!,
                now,
                cancellationToken);
        }
        else if (estimateEdit is { Changed: true, ChangesCurrent: true })
        {
            await EfCaseReportGenerationStore.MarkWorkStaleAsync(
                context,
                request.CaseId,
                workId,
                "current_estimate_saved",
                now,
                cancellationToken);
        }
        else if (guideEntries is not null
            && (guideEntries.Recorded.Count > 0 || adopted is not null))
        {
            await EfValuationStore.MarkStaleIfNeededAsync(
                context,
                request.CaseId,
                workId,
                guideEntries.Before,
                adopted is null ? guideEntries.After : EfValuationStore.WithApplied(guideEntries.After, adopted),
                now,
                cancellationToken);
        }

        // Every work's report prints the Case's Received date, so once the
        // Audit exists a change moves the Inspection's report too.
        if (data.ReceivedDate != beforeData.ReceivedDate && workId != request.CaseId)
        {
            await EfCaseReportGenerationStore.MarkWorkStaleAsync(
                context,
                request.CaseId,
                request.CaseId,
                CaseReportStaleReasons.AssessmentFactsChanged,
                now,
                cancellationToken);
        }

        try
        {
            await context.SaveChangesAsync(cancellationToken);
            // What the Case is missing, where the save has not decided it:
            // read from the rows just written, in the transaction that wrote them.
            readiness ??= await ReadinessAsync(context, request.CaseId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new CaseVersionConflictException(
                request.CaseId,
                request.ExpectedVersion,
                request.ExpectedVersion + 1);
        }
        catch (DbUpdateException exception) when (IsWorkflowEventVersionCollision(exception))
        {
            // Another mutation took the same next version between this
            // transaction's read and its commit. The unique
            // (CaseId, AfterVersion) index caught it, and the caller must
            // re-read rather than have its write silently ordered after work
            // it never saw.
            throw new CaseVersionConflictException(
                request.CaseId,
                request.ExpectedVersion,
                request.ExpectedVersion + 1);
        }

        // The save's answer is projected from the rows this transaction holds
        // and wrote (#1951): the tracked workflow, snapshot and Case, the
        // assessment fields the write set kept current, and the specification
        // the save carried with its lines. None of it is read back, so the version
        // is this save's own, not a later read's. Every write above goes
        // through the tracker; a bulk write to one of these rows would have to
        // refresh the tracked entity too.
        return Project(snapshot, workflow, assessmentFields, estimateEdit?.Entity, configuration, readiness, wasReplay: false)
            with { SessionLease = sessionLease };
    }

    /// <summary>
    /// A replayed save's answer, read afresh: the work as the first save left
    /// it, with the specification that save carried (<paramref name="estimateId"/>)
    /// rather than whichever Draft is latest. A committed save projects from
    /// the rows it holds instead (<see cref="Project"/>).
    /// </summary>
    private static async Task<SaveCaseWorkspaceResult> ProjectAsync(
        PegasusDbContext context,
        Guid caseId,
        Guid workId,
        CaseWorkflowConfiguration configuration,
        Guid? estimateId,
        bool wasReplay,
        CancellationToken cancellationToken)
    {
        var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: false)
            .SingleAsync(item => item.WorkId == workId, cancellationToken);
        var workflow = await context.CaseWorkflows.AsNoTracking()
            .Include(item => item.Case)
            .ThenInclude(item => item.Principal)
            .SingleAsync(item => item.CaseId == caseId, cancellationToken);
        // The specification's own lines, read with it: a line cannot outlive
        // its specification, so a specification not found has none.
        var estimate = estimateId is null
            ? null
            : await context.CaseRepairSpecifications
                .AsNoTracking()
                .Include(item => item.Lines)
                .SingleOrDefaultAsync(item => item.WorkId == workId && item.Id == estimateId, cancellationToken);
        var fields = await context.CaseAssessmentFields.AsNoTracking()
            .Where(item => item.WorkId == workId)
            .ToArrayAsync(cancellationToken);
        var readiness = await ReadinessAsync(context, caseId, cancellationToken);
        return Project(snapshot, workflow, fields, estimate, configuration, readiness, wasReplay);
    }

    private static async Task<CaseReadinessEvaluation> ReadinessAsync(
        PegasusDbContext context, Guid caseId, CancellationToken cancellationToken) =>
        CaseReadiness.Evaluate(await CaseReadinessReads
            .Facts(context, context.CaseWorkflows.Where(item => item.CaseId == caseId))
            .SingleAsync(cancellationToken));

    /// <summary>
    /// The whole Case surface after a save, from the work's snapshot, the
    /// workflow with its Case and Principal, the work's assessment fields and
    /// the specification the save carried, whether those rows were just read
    /// or are the ones the save's own transaction holds.
    /// </summary>
    private static SaveCaseWorkspaceResult Project(
        CaseDataSnapshotEntity snapshot,
        CaseWorkflowEntity workflow,
        IReadOnlyCollection<CaseAssessmentFieldEntity> fields,
        CaseRepairSpecificationEntity? estimate,
        CaseWorkflowConfiguration configuration,
        CaseReadinessEvaluation readiness,
        bool wasReplay)
    {
        var orderedFields = fields.OrderBy(item => item.FieldPath, StringComparer.Ordinal).ToArray();
        var lines = estimate is null
            ? []
            : estimate.Lines.OrderBy(line => line.Position).ToArray();
        return new(
            EfCaseDataStore.Decided(EfCaseDataStore.Map(snapshot, workflow), configuration, readiness),
            EfCaseAssessmentStore.Map(
                workflow,
                orderedFields,
                lines,
                snapshot.Fields.ToArray(),
                snapshot.Work.Case.CorrectedReceivedAtUtc ?? snapshot.OriginReceivedAtUtc,
                snapshot.Work.HistoryCheckPreviousTotalLoss),
            estimate is null ? null : EfRepairSpecificationStore.Map(estimate),
            wasReplay);
    }

    /// <summary>
    /// The lease a replayed session save hands back: the caller's own live
    /// lease as it stands, token and expiry, while they still hold it; null
    /// when they do not, and the page then reads. Nothing is written.
    /// </summary>
    private async Task<CaseSessionLease?> RetainedSessionLeaseAsync(
        PegasusDbContext context,
        SaveCaseWorkspaceRequest request,
        CancellationToken cancellationToken)
    {
        var workflow = await context.CaseWorkflows.AsNoTracking()
            .SingleOrDefaultAsync(item => item.CaseId == request.CaseId, cancellationToken);
        return workflow is not null
            && CaseEditAuthority.CanResume(
                CaseMutationGuard.RetainedHolderKind(workflow.EditLeaseHolderKind),
                workflow.EditLeaseHolder,
                workflow.EditLeaseExpiresAtUtc,
                request.Actor,
                UtcNow())
            && CaseMutationGuard.RetainedLeaseToken(workflow) is { } token
            && workflow.EditLeaseExpiresAtUtc is { } expiresAtUtc
                ? new CaseSessionLease(token, expiresAtUtc)
                : null;
    }

    /// <summary>
    /// The Case's accepted mileage in miles, as this save leaves it: a
    /// calculated Engineer's Value records the Case's own mileage, never a
    /// guide card's (operator, 24 September 2026), and none while the Case has
    /// none (operator, 26 September 2026).
    /// </summary>
    private static long? CaseMileageInMiles(IReadOnlyList<CaseDataFieldEntity> fields)
    {
        if (!long.TryParse(
                CaseDataFieldValues.Accepted(fields, CaseDataFieldNames.VehicleMileage),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var reading))
        {
            return null;
        }
        var unit = CaseOdometer.TryParseUnit(
            CaseDataFieldValues.Accepted(fields, CaseDataFieldNames.VehicleMileageUnit),
            out var recorded)
            ? recorded
            : CaseOdometerUnit.Miles;
        return (long)Math.Round(
            CaseOdometer.Display(reading, unit, CaseOdometerUnit.Miles),
            MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// The specification a replayed save wrote, as its own history entry
    /// recorded it; null when the save carried none it changed.
    /// </summary>
    private static async Task<Guid?> ReplayedEstimateIdAsync(
        PegasusDbContext context,
        Guid caseId,
        string operationKey,
        CancellationToken cancellationToken)
    {
        var after = await EfRepairSpecificationStore.ReplayedCaseAfterJsonAsync(
            context, caseId, operationKey, EventType, cancellationToken);
        if (after is null)
        {
            return null;
        }

        using var document = JsonDocument.Parse(after);
        return document.RootElement.TryGetProperty("estimate", out var estimate)
            && estimate.ValueKind == JsonValueKind.Object
            && estimate.TryGetProperty("id", out var id)
            && id.TryGetGuid(out var estimateId)
            ? estimateId
            : null;
    }

    /// <summary>
    /// The save session this save carries on, or null when it opens one. It
    /// carries one on when the line at the Case's version is the same person's
    /// Case save, nothing else has been written to the Case since (an event
    /// that moves no version, a Case note or a take-over, records the version
    /// it found), and the edit lease was neither claimed nor released at that
    /// version: a session save keeps its lease, so the lease the page holds
    /// came through the previous save, while a save that ended its lease leaves
    /// none behind and any later save at that version needs a claim, recorded
    /// at it. Done, or a link away from the Case, releases it; a lapsed lease
    /// claimed again, or a colleague's take-over, is a claim. Only a session
    /// save asks; an Automation write keeps its own line without reading. One
    /// command reads it all.
    /// </summary>
    private static async Task<SaveSession?> ContinuedSessionAsync(
        PegasusDbContext context,
        Guid caseId,
        long version,
        ActionActor actor,
        CancellationToken cancellationToken)
    {
        var claim = EfCaseWorkflowStore.ClaimLeaseOperationKind;
        var release = EfCaseWorkflowStore.ReleaseLeaseOperationKind;
        var changes = VehicleRegistrationChanges.Records(context, caseId);
        var atVersion = await context.CaseWorkflowEvents.AsNoTracking()
            .Where(item => item.CaseId == caseId && item.AfterVersion == version)
            .Select(item => new
            {
                RegistrationChange = changes.Any(change => change.CorrelationId == item.OperationKey),
                item.EventType,
                item.ActorKind,
                item.ActorSubjectId,
                item.Reason,
                item.BeforeVersion,
                Claims = context.CaseEditLeaseOperations.Count(operation =>
                    operation.CaseId == caseId && operation.ResultVersion == version && operation.OperationKind == claim),
                Releases = context.CaseEditLeaseOperations.Count(operation =>
                    operation.CaseId == caseId && operation.ResultVersion == version && operation.OperationKind == release)
            })
            .Take(2)
            .ToArrayAsync(cancellationToken);
        return atVersion is [var only]
            && only.EventType == EventType
            && only.ActorKind == actor.Kind.ToString()
            && only.ActorSubjectId == actor.SubjectId
            && only.Claims == 0
            && only.Releases == 0
            && !only.RegistrationChange
                ? new SaveSession(only.Reason ?? string.Empty, only.BeforeVersion)
                : null;
    }

    /// <summary>The session's line so far and the version the session opened at.</summary>
    private sealed record SaveSession(string Line, long OpenedAtVersion);

    /// <summary>
    /// The Engineer's changes to the report's narrative blocks (v28 P30). A
    /// row is held only for a block whose heading, wording, order or presence
    /// the Engineer changed, so a block left out of the submission is reset to
    /// tracking its fields rather than deleted: the Case's row history is
    /// append-and-amend, like every other Case-owned table.
    /// </summary>
    private static async Task<bool> SaveReportWordingAsync(
        PegasusDbContext context,
        SaveCaseWorkspaceRequest request,
        Guid workId,
        IReadOnlyList<CaseReportWording> blocks,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var existing = await context.CaseReportWordings
            .Where(item => item.WorkId == workId)
            .ToListAsync(cancellationToken);
        var submitted = blocks.ToDictionary(block => block.Key, StringComparer.Ordinal);
        var changed = false;

        foreach (var row in existing.Where(item => !submitted.ContainsKey(item.BlockKey)))
        {
            // A manual paragraph left out is one the Engineer deleted; a
            // standard block left out tracks its fields again.
            var included = !row.Manual;
            if (row.Title is null && row.Text is null && row.Order is null && row.Included == included)
            {
                continue;
            }
            row.Title = null;
            row.Text = null;
            row.Order = null;
            row.Included = included;
            row.UpdatedBy = request.Actor.SubjectId;
            row.UpdatedAtUtc = now;
            changed = true;
        }

        foreach (var block in blocks)
        {
            var row = existing.SingleOrDefault(item =>
                string.Equals(item.BlockKey, block.Key, StringComparison.Ordinal));
            if (row is null)
            {
                // A block that changed nothing needs no row of its own.
                if (block.Title is null && block.Text is null && block.Order is null
                    && block.Included && !block.Manual)
                {
                    continue;
                }
                context.CaseReportWordings.Add(new CaseReportWordingEntity
                {
                    Id = Guid.NewGuid(),
                    WorkId = workId,
                    BlockKey = block.Key,
                    Title = block.Title,
                    Text = block.Text,
                    Order = block.Order,
                    Included = block.Included,
                    Manual = block.Manual,
                    UpdatedBy = request.Actor.SubjectId,
                    UpdatedAtUtc = now,
                });
                changed = true;
                continue;
            }
            if (row.Title == block.Title && row.Text == block.Text && row.Order == block.Order
                && row.Included == block.Included && row.Manual == block.Manual)
            {
                continue;
            }
            row.Title = block.Title;
            row.Text = block.Text;
            row.Order = block.Order;
            row.Included = block.Included;
            row.Manual = block.Manual;
            row.UpdatedBy = request.Actor.SubjectId;
            row.UpdatedAtUtc = now;
            changed = true;
        }

        return changed;
    }

    private static CaseCompleteness Completeness(CaseDataSnapshotEntity snapshot) => new(
        snapshot.Work.Case.InstructionComplete,
        snapshot.Work.Case.ImagesComplete);

    internal static string RequestHash(SaveCaseWorkspaceRequest request)
    {
        // A registration change alters the values its caller did not send, so
        // the repeat of one is compared on what the caller sent.
        var vehicle = request.Vehicle;
        var fromCase = request.ClearVehicleData ? request.VehicleValuesFromCase : CaseVehicleValues.None;
        if (vehicle is not null && fromCase != CaseVehicleValues.None)
        {
            vehicle = vehicle with
            {
                Make = fromCase.HasFlag(CaseVehicleValues.Make) ? null : vehicle.Make,
                Model = fromCase.HasFlag(CaseVehicleValues.Model) ? null : vehicle.Model,
                Year = fromCase.HasFlag(CaseVehicleValues.Year) ? null : vehicle.Year,
                // A figure and a unit the caller did not send are the Case's or a
                // picked line's, which the change itself withdraws.
                Odometer = vehicle.Odometer is { } odometer
                    ? new(
                        fromCase.HasFlag(CaseVehicleValues.Odometer) ? null : odometer.OriginalValue,
                        fromCase.HasFlag(CaseVehicleValues.OdometerUnit) ? null : odometer.OriginalUnit,
                        fromCase.HasFlag(CaseVehicleValues.OdometerUnit) ? null : odometer.DisplayUnit)
                    : null
            };
        }

        var material = JsonSerializer.Serialize(
            new
            {
                Command = "save_case_workspace",
                request.CaseId,
                request.ExpectedVersion,
                ActorKind = request.Actor.Kind.ToString(),
                request.Actor.SubjectId,
                Roles = request.Actor.Roles
                    .OrderBy(role => role)
                    .Select(role => role.ToString())
                    .ToArray(),
                request.OperationKey,
                request.Reason,
                request.EditLeaseToken,
                request.Work,
                request.Overview,
                request.Inspection,
                Vehicle = vehicle,
                request.Damage,
                request.ImagePreparation,
                request.Valuation,
                request.Estimate,
                request.Settlement,
                request.Report,
                request.ReportWording,
                // Always null: a save states no completeness. It keeps the
                // material, and so the replays recorded before, as they were.
                Completeness = (object?)null
            },
            JsonOptions);
        // A posted Mileage source line, whether the mileage was typed and
        // whether the box was left as it opened are part of the request: the
        // same key with any of them changed is not a replay. Each is added only
        // when it is not its default, so with all three at their defaults the
        // material is as it always was and replays recorded before still match.
        if (request.MileageTyped)
        {
            material += "|mileageTyped";
        }

        if (request.MileageUnchangedSinceOpen)
        {
            material += "|mileageUnchangedSinceOpen";
        }

        if (request.ClearVehicleData)
        {
            material += "|clearVehicleData";
        }

        if (fromCase != CaseVehicleValues.None)
        {
            material += $"|vehicleValuesFromCase:{fromCase}";
        }

        if (request.VehicleValuesSent != CaseVehicleValues.None)
        {
            material += $"|vehicleValuesSent:{request.VehicleValuesSent}";
        }

        if (request.MileageSourceId is { } sourceId)
        {
            material += $"|mileageSourceId:{sourceId:D}";
        }

        // So are the report a save names and its changed values, in one order.
        if (request.OriginalReport is { } originalReport)
        {
            material += $"|originalReport:{JsonSerializer.Serialize(originalReport, JsonOptions)}";
        }

        if (request.MileageUnitSent is { } unitSent)
        {
            material += $"|mileageUnitSent:{unitSent}";
        }

        return CaseOperationReplay.Hash(material);
    }

    private static bool IsWorkflowEventVersionCollision(DbUpdateException exception) =>
        exception.InnerException?.Message.Contains(
            "IX_CaseWorkflowEvents_CaseId_AfterVersion",
            StringComparison.Ordinal) == true;

    private DateTimeOffset UtcNow()
    {
        var now = timeProvider.GetUtcNow();
        return now.Offset == TimeSpan.Zero ? now : now.ToUniversalTime();
    }

    private static CaseEditableData EffectiveReportData(
        IReadOnlyList<CaseDataFieldEntity> fields)
    {
        string? Current(string fieldName) => CaseDataFieldValues.Current(fields, fieldName);
        long? CurrentLong(string fieldName) => Current(fieldName) is { } value
            ? long.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture)
            : null;
        DateOnly? CurrentDate(string fieldName) => Current(fieldName) is { } value
            ? DateOnly.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture)
            : null;
        CaseInspectionMode? CurrentInspectionMode() =>
            Current(CaseDataFieldNames.InspectionMode) is { } value
                ? CaseDataFieldWriter.ParseInspectionMode(value)
                : null;

        return new(
            ClaimantName: Current(CaseDataFieldNames.ClaimantName),
            ClaimNumber: Current(CaseDataFieldNames.ClaimNumber),
            VehicleRegistration: Current(CaseDataFieldNames.VehicleRegistration),
            VehicleMake: Current(CaseDataFieldNames.VehicleMake),
            VehicleModel: Current(CaseDataFieldNames.VehicleModel),
            VehicleMileage: CurrentLong(CaseDataFieldNames.VehicleMileage),
            VehicleMileageUnit: CaseOdometer.UnitOf(
                CurrentLong(CaseDataFieldNames.VehicleMileage),
                Current(CaseDataFieldNames.VehicleMileageUnit)),
            IncidentDate: CurrentDate(CaseDataFieldNames.IncidentDate),
            InspectionDate: CurrentDate(CaseDataFieldNames.InspectionDate),
            InspectionAddress: Current(CaseDataFieldNames.InspectionAddress),
            InspectionMode: CurrentInspectionMode(),
            VehicleYear: Current(CaseDataFieldNames.VehicleYear));
    }
}

/// <summary>
/// A Case's Claim source must be an active Claim Source contact when the Case is
/// created with it or the choice changes: a form rendered before the record was
/// deactivated, or an id that is not a Claim Source, fails closed.
/// </summary>
internal static class ClaimSourceChoice
{
    public static async Task RequireActiveAsync(
        PegasusDbContext context, Guid? claimSourceId, CancellationToken cancellationToken)
    {
        if (claimSourceId is { } id && !await context.Organizations.AsNoTracking().AnyAsync(
                item => item.Id == id && item.Active && item.Role == "claim_source", cancellationToken))
        {
            throw new InvalidOperationException("The selected claim source is not an active Claim source record.");
        }
    }
}
