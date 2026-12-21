using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Reports;
using Pegasus.Core.Vehicle;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

internal sealed class EfVehicleLookupPressStore(
    IDbContextFactory<PegasusDbContext> contextFactory,
    TimeProvider timeProvider) : IVehicleLookupPressStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly string PolicyVersion =
        $"{VehicleLookupFillPolicy.PolicyKey}/v{VehicleLookupFillPolicy.PolicyVersion}";

    public async Task<VehicleLookupObservation?> PreflightPressAsync(
        PressVehicleLookupCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var check = await CheckPressAsync(context, command, timeProvider.GetUtcNow(), cancellationToken);
        return check.Replay;
    }

    public Task<VehicleLookupObservation> RecordPressAsync(
        PressVehicleLookupCommand command,
        VehicleLookupProcessedOutcome outcome,
        VehicleLookupWorkState state,
        CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(
            token => RecordPressOnceAsync(command, outcome, state, token), cancellationToken);

    public Task<AppliedVehicleLookupPicks> ApplyPicksAsync(
        ApplyVehicleLookupPicksCommand command,
        CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(
            token => ApplyPicksOnceAsync(command, token), cancellationToken);

    private async Task<VehicleLookupObservation> RecordPressOnceAsync(
        PressVehicleLookupCommand command,
        VehicleLookupProcessedOutcome outcome,
        VehicleLookupWorkState state,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(outcome);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, command.CaseId, cancellationToken);
        var now = timeProvider.GetUtcNow();
        var check = await CheckPressAsync(context, command, now, cancellationToken);
        if (check.Replay is { } replayed)
        {
            return replayed;
        }
        var workflow = check.Workflow!;
        var fingerprint = check.Fingerprint;

        // Settled as the Worker settles a finished lookup: there is nothing to
        // run. The request row also tells the automatic lookup that this
        // registration was asked, so it does not fill what the person left.
        var result = outcome.Result;
        var observationId = Guid.NewGuid();
        var workItem = new ExternalWorkItemEntity
        {
            Id = Guid.NewGuid(),
            CaseId = command.CaseId,
            Kind = Pegasus.Core.Custody.ExternalWorkKinds.VehicleLookup,
            OperationKey = command.OperationKey,
            State = state == VehicleLookupWorkState.Completed ? "completed" : "failed",
            AttemptCount = 1,
            DueAtUtc = now,
            CompletedAtUtc = state == VehicleLookupWorkState.Completed ? now : null,
            ExternalReceipt = result.ResponseIdentity,
            FailureCode = result.Failure?.Code
        };
        var request = new VehicleLookupRequestEntity
        {
            WorkItemId = workItem.Id,
            WorkItem = workItem,
            CaseId = command.CaseId,
            Registration = command.Registration,
            OperationKey = command.OperationKey,
            RequestFingerprint = fingerprint,
            RequestedByKind = command.Actor.Kind.ToString(),
            RequestedBySubjectId = command.Actor.SubjectId,
            RequestedByRolesJson = EfVehicleWorkflowStore.RolesJson(command.Actor),
            RequestedAtUtc = now,
            ResultingCaseVersion = workflow.Version
        };
        var observation = EfVehicleLookupWorkStore.NewObservation(
            observationId,
            workItem.Id,
            workItem.AttemptCount,
            outcome,
            EfVehicleLookupWorkStore.FreshEstimateJson(outcome.Estimate),
            now);
        observation.Request = request;
        if (result.Failure is not null)
        {
            workItem.FailureReason = $"Vehicle lookup returned the typed outcome '{observation.Outcome}'.";
        }
        context.ExternalWorkItems.Add(workItem);
        context.VehicleLookupRequests.Add(request);
        context.VehicleLookupObservations.Add(observation);
        context.ActionHistory.Add(new()
        {
            Id = Guid.NewGuid(),
            AggregateType = "case",
            AggregateId = command.CaseId.ToString("D"),
            EventKind = $"vehicle_lookup_{observation.Outcome}",
            ActorKind = command.Actor.Kind.ToString(),
            ActorSubjectId = command.Actor.SubjectId,
            ActorRolesJson = EfVehicleWorkflowStore.RolesJson(command.Actor),
            OccurredAtUtc = now,
            Outcome = state == VehicleLookupWorkState.Completed ? "Succeeded" : "Failed",
            CorrelationId = command.OperationKey,
            Reason = result.Failure?.Code,
            AfterJson = JsonSerializer.Serialize(
                new { observationId, workItemId = workItem.Id, command.Registration }, JsonOptions),
            PolicyVersion = PolicyVersion
        });

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return EfVehicleLookupWorkStore.MapObservation(observation);
    }

    private sealed record PressCheck(
        VehicleLookupObservation? Replay,
        CaseWorkflowEntity? Workflow,
        string Fingerprint);

    /// <summary>
    /// The press's refusals and its replay: asked before DVLA and DVSA are,
    /// and again under the Case's lock as the answer is recorded.
    /// </summary>
    private static async Task<PressCheck> CheckPressAsync(
        PegasusDbContext context,
        PressVehicleLookupCommand command,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var fingerprint = Hash(new
        {
            command.CaseId,
            command.Registration,
            ActorKind = command.Actor.Kind.ToString(),
            command.Actor.SubjectId,
            command.OperationKey
        });
        var replay = await context.VehicleLookupObservations.AsNoTracking()
            .Include(item => item.Request)
            .Where(item => item.Request.CaseId == command.CaseId
                && item.Request.OperationKey == command.OperationKey)
            .FirstOrDefaultAsync(cancellationToken);
        if (replay is not null)
        {
            return replay.Request.RequestFingerprint == fingerprint
                ? new(EfVehicleLookupWorkStore.MapObservation(replay), null, fingerprint)
                : throw new VehicleOperationConflictException(command.CaseId, command.OperationKey);
        }
        if (await EfVehicleWorkflowStore.OperationKeyExistsAsync(
            context, command.CaseId, command.OperationKey, cancellationToken))
        {
            throw new VehicleOperationConflictException(command.CaseId, command.OperationKey);
        }

        var workflow = await CaseMutationGuard.RequireMutableAsync(context, command.CaseId, cancellationToken);
        CaseMutationGuard.RequireWriteVersion(workflow, command.Actor, command.ExpectedCaseVersion);
        EfVehicleWorkflowStore.RequireVehicleDataWritable(workflow);
        CaseMutationGuard.RequireLease(workflow, command.Actor, command.EditLeaseToken, now);

        // What the Case page shows is looked up, and nothing else.
        var workId = await CaseWorkScope.CurrentIdAsync(context, command.CaseId, cancellationToken);
        var registrationFields = await context.CaseDataFields.AsNoTracking()
            .Where(item => item.WorkId == workId
                && item.FieldName == CaseDataFieldNames.VehicleRegistration)
            .Select(item => new { item.ValueKind, item.Value })
            .ToListAsync(cancellationToken);
        var held = EfVehicleWorkflowStore.CurrentRegistration(
                registrationFields.Select(item => (item.ValueKind, item.Value)))
            ?? throw new AcceptedVehicleRegistrationRequiredException(command.CaseId);
        return string.Equals(held, command.Registration, StringComparison.Ordinal)
            ? new(null, workflow, fingerprint)
            : throw new AcceptedVehicleRegistrationConflictException(command.CaseId);
    }

    private async Task<AppliedVehicleLookupPicks> ApplyPicksOnceAsync(
        ApplyVehicleLookupPicksCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var requestHash = Hash(new
        {
            command.CaseId,
            command.ObservationId,
            command.Picks,
            ActorKind = command.Actor.Kind.ToString(),
            command.Actor.SubjectId,
            command.OperationKey
        });
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, command.CaseId, cancellationToken);

        var replay = await context.CaseWorkflowEvents.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.CaseId == command.CaseId && item.OperationKey == command.OperationKey,
                cancellationToken);
        if (replay is not null)
        {
            return replay.RequestHash == requestHash
                ? new(replay.AfterVersion, null)
                : throw new CaseOperationConflictException(command.CaseId, command.OperationKey);
        }

        var workflow = await context.CaseWorkflows
            .Include(item => item.DueWork)
            .Include(item => item.Case)
            .ThenInclude(item => item.Principal)
            .SingleOrDefaultAsync(item => item.CaseId == command.CaseId, cancellationToken)
            ?? throw new KeyNotFoundException($"Case '{command.CaseId}' was not found.");
        var now = timeProvider.GetUtcNow();
        CaseMutationGuard.RequireLease(workflow, command.Actor, command.EditLeaseToken, now);
        CaseMutationGuard.RequireWriteVersion(workflow, command.Actor, command.ExpectedCaseVersion);
        CaseMutationGuard.RequireMutable(workflow);
        EfVehicleWorkflowStore.RequireVehicleDataWritable(workflow);

        var observationEntity = await context.VehicleLookupObservations.AsNoTracking()
            .Include(item => item.Request)
            .SingleOrDefaultAsync(
                item => item.Id == command.ObservationId && item.Request.CaseId == command.CaseId,
                cancellationToken)
            ?? throw new InvalidOperationException("The lookup does not belong to this Case.");
        var workId = await CaseWorkScope.CurrentIdAsync(context, command.CaseId, cancellationToken);
        var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: true)
            .SingleOrDefaultAsync(item => item.WorkId == workId, cancellationToken)
            ?? throw new InvalidDataException(
                "The accepted case has no typed data snapshot for its current work.");
        if (!string.Equals(
            CaseDataFieldWriter.Registration(snapshot), observationEntity.Registration, StringComparison.Ordinal))
        {
            throw new AcceptedVehicleRegistrationConflictException(command.CaseId);
        }

        var observation = EfVehicleLookupWorkStore.MapObservation(observationEntity);
        var offered = VehicleLookupPicks.Offered(observation);
        string? Picked(VehicleLookupPick pick) =>
            command.Picks.Contains(pick) ? offered.GetValueOrDefault(pick) : null;

        var beforeData = CaseDataFieldWriter.ReadEditable(snapshot);
        var beforeVehicle = EfVehicleLookupWorkStore.ReportVehicleDependencies(snapshot.Fields);
        var beforeMileageField = CaseDataFieldValues.CurrentField(
            snapshot.Fields, CaseDataFieldNames.VehicleMileage);
        var beforeMileageOrigin = beforeMileageField is null
            ? null
            : EfCaseDataStore.Source(beforeMileageField);
        // Readiness belongs to the Case's own work and moves only while it has
        // no Audit (decision M).
        var movesCase = workId == command.CaseId;
        var awaitsVehicle = movesCase && workflow.State == nameof(CaseLifecycleState.NotReady);
        var vehicleBefore = awaitsVehicle
            ? CaseInstructionCompleteness.VehicleGate(snapshot, CaseLifecycleState.NotReady, CaseGarageFacts.None)
            : CaseVehicleGate.Open;
        var changed = false;

        foreach (var (pick, fieldName) in new[]
        {
            (VehicleLookupPick.Make, CaseDataFieldNames.VehicleMake),
            (VehicleLookupPick.Model, CaseDataFieldNames.VehicleModel),
            (VehicleLookupPick.Year, CaseDataFieldNames.VehicleYear)
        })
        {
            if (Picked(pick) is { } value
                && !VehicleLookupPicks.Matches(
                    pick, value, CaseDataFieldValues.Accepted(snapshot.Fields, fieldName), null))
            {
                CaseDataFieldWriter.SetLookupPick(
                    snapshot,
                    fieldName,
                    value,
                    observation.Id,
                    $"{observation.Provenance.Provider}/{observation.Provenance.ProviderVersion}",
                    command.Actor,
                    now);
                changed = true;
            }
        }

        var mileagePicked = false;
        if (Picked(VehicleLookupPick.Mileage) is { } milesText
            && observation.Estimate is { } estimate)
        {
            var miles = long.Parse(milesText, NumberStyles.None, CultureInfo.InvariantCulture);
            if (!VehicleLookupPicks.Matches(
                VehicleLookupPick.Mileage,
                milesText,
                CaseDataFieldValues.Accepted(snapshot.Fields, CaseDataFieldNames.VehicleMileage),
                CaseDataFieldValues.Accepted(snapshot.Fields, CaseDataFieldNames.VehicleMileageUnit)))
            {
                var candidate = await LookupCandidateAsync(
                    context, workId, observation, estimate, miles, now, cancellationToken);
                CaseDataFieldWriter.ApplyMileagePick(context, snapshot, miles, candidate, command.Actor, now);
                await WorkMileageLedger.RecordStaffActionAsync(
                    context, snapshot, command.Actor, command.OperationKey, now, cancellationToken,
                    pickedCandidateId: candidate.Id);
                mileagePicked = true;
                changed = true;
            }
        }

        string[] paths = [AssessmentVocabulary.VehicleType, .. AssessmentVocabulary.LookupDerivedPaths];
        var assessment = await context.CaseAssessmentFields
            .Where(item => item.WorkId == workId && paths.Contains(item.FieldPath))
            .ToListAsync(cancellationToken);
        var beforeAssessment = assessment.ToDictionary(
            item => item.FieldPath, item => (string?)item.Value, StringComparer.Ordinal);
        var beforeFields = new Dictionary<string, object?>(StringComparer.Ordinal);
        var afterFields = new Dictionary<string, object?>(StringComparer.Ordinal);
        // The Vehicle type is the person's working value; the rest are facts
        // only a lookup records, so they stay recorded as the lookup's.
        foreach (var (pick, path) in new[]
        {
            (VehicleLookupPick.VehicleType, AssessmentVocabulary.VehicleType),
            (VehicleLookupPick.EngineCc, AssessmentVocabulary.VehicleEngineCc),
            (VehicleLookupPick.Fuel, AssessmentVocabulary.VehicleFuel),
            (VehicleLookupPick.Colour, AssessmentVocabulary.VehicleColour),
            (VehicleLookupPick.TaxExpiry, AssessmentVocabulary.VehicleTaxExpiry),
            (VehicleLookupPick.MotExpiry, AssessmentVocabulary.VehicleMotExpiry)
        })
        {
            var existing = assessment.SingleOrDefault(item => item.FieldPath == path);
            if (Picked(pick) is not { } value
                || VehicleLookupPicks.Matches(pick, value, existing?.Value, null))
            {
                continue;
            }

            beforeFields[path] = existing?.Value;
            afterFields[path] = value;
            var theirs = pick == VehicleLookupPick.VehicleType;
            var written = AssessmentFieldWriter.Write(
                context,
                workId,
                existing,
                path,
                value,
                theirs ? command.Actor.Kind : ActorKind.Automation,
                theirs ? command.Actor.SubjectId : VehicleLookupFillPolicy.RecorderId,
                now);
            if (existing is null)
            {
                assessment.Add(written);
            }
            changed = true;
        }

        if (!changed)
        {
            return new(workflow.Version, null);
        }

        if (movesCase
            && (CaseInstructionCompleteness.CompleteIfPresent(snapshot)
                || (awaitsVehicle
                    && !vehicleBefore.IsOpen
                    && CaseInstructionCompleteness.VehicleGate(
                        snapshot, CaseLifecycleState.NotReady, CaseGarageFacts.None).IsOpen)))
        {
            await CaseInstructionCompleteness.ApplyReadinessAsync(
                context, workflow, snapshot, now, cancellationToken);
        }

        var afterData = CaseDataFieldWriter.ReadEditable(snapshot);
        var freshness = CaseReportFreshness.ClassifyVehicle(
            beforeVehicle, EfVehicleLookupWorkStore.ReportVehicleDependencies(snapshot.Fields));
        if (!freshness.IsStale)
        {
            freshness = CaseReportFreshness.ClassifyAssessment(
                beforeAssessment,
                assessment.ToDictionary(item => item.FieldPath, item => (string?)item.Value, StringComparer.Ordinal));
        }

        var beforeVersion = workflow.Version;
        // Using the ticked values is a save of the edit session, so the page
        // keeps its lease on the next token.
        var sessionLease = CaseMutationGuard.CompleteSessionWrite(workflow, continuesSession: true, now);
        CaseMutationHistory.Add(
            context,
            workflow,
            command.Actor,
            command.OperationKey,
            CaseWorkspaceChangeSummary.Summarise(
                CaseWorkspaceChangeSummary.Parts(
                    beforeData, afterData, beforeFields, afterFields, estimateChanged: false, imagesPrepared: 0),
                reason: null),
            EfCaseWorkspaceStore.EventType,
            requestHash,
            beforeVersion,
            workflow.Version,
            JsonSerializer.Serialize(new { Data = beforeData, Fields = beforeFields }, JsonOptions),
            JsonSerializer.Serialize(
                new { Data = afterData, Fields = afterFields, LookupObservationId = observation.Id }, JsonOptions),
            PolicyVersion,
            now);
        if (mileagePicked)
        {
            await EfVehicleLookupWorkStore.RecordEstimateDispositionAsync(
                context,
                workflow,
                beforeMileageOrigin,
                CaseDataFieldValues.CurrentField(snapshot.Fields, CaseDataFieldNames.VehicleMileage),
                command.Actor,
                beforeVersion,
                now,
                cancellationToken);
        }
        if (freshness.IsStale)
        {
            await EfCaseReportGenerationStore.MarkWorkStaleAsync(
                context, command.CaseId, workId, freshness.ReasonCode!, now, cancellationToken);
        }

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(workflow.Version, sessionLease);
    }

    /// <summary>
    /// The pressed answer's MOT figure as a candidate, recorded only when the
    /// person takes it: an unticked figure is never judged.
    /// </summary>
    private static async Task<WorkMileageCandidateEntity> LookupCandidateAsync(
        PegasusDbContext context,
        Guid workId,
        VehicleLookupObservation observation,
        CollisionEngineers.MotMileage.MotMileageEstimate estimate,
        long miles,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var exact = MotMileagePackage.IsExactReading(estimate.MethodKey);
        var source = exact ? MileageCandidateSource.ExactMot : MileageCandidateSource.MotEstimate;
        var sourceKind = source.ToString();
        var identity = observation.Id.ToString("D");
        var existing = await context.WorkMileageCandidates.SingleOrDefaultAsync(
            item => item.WorkId == workId && item.SourceKind == sourceKind
                && item.SourceIdentity == identity && item.Occurrence == estimate.MethodKey,
            cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var candidate = new WorkMileageCandidateEntity
        {
            Id = Guid.NewGuid(),
            WorkId = workId,
            SourceKind = sourceKind,
            Rank = WorkMileagePolicy.GetRank(source),
            SourceIdentity = identity,
            DataSourceKind = CaseDataCodes.VehicleLookup,
            DataSourceLabel = $"{observation.Provenance.Provider}/{observation.Provenance.ProviderVersion}",
            Occurrence = estimate.MethodKey,
            Value = miles,
            Unit = VehicleMileageUnit.Miles.ToString(),
            ObservedAtUtc = observation.Provenance.RetrievedAtUtc,
            Qualifier = nameof(MileageCandidateQualifier.Reading),
            Registration = observation.Registration,
            PolicyKey = estimate.MethodKey,
            PolicyVersion = estimate.MethodVersion
        };
        context.WorkMileageCandidates.Add(candidate);
        context.WorkMileageDecisions.Add(new()
        {
            Id = Guid.NewGuid(),
            CandidateId = candidate.Id,
            Sequence = 1,
            CheckOutcome = (exact ? MileageCheckOutcome.Passed : MileageCheckOutcome.NotCheckedYet).ToString(),
            Decision = "Held",
            ObservationId = observation.Id,
            DecidedAtUtc = now
        });
        return candidate;
    }

    private static string Hash(object material) =>
        Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(material, JsonOptions))));
}
