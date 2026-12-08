using System.Globalization;
using CollisionEngineers.MotMileage;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.Intake;
using Pegasus.Core.Vehicle;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>Loads and records one work's mileage ledger, including pending rows.</summary>
internal sealed class WorkMileageLedger(
    PegasusDbContext context,
    Guid workId,
    List<WorkMileageCandidateEntity> candidates,
    List<WorkMileageDecisionEntity> decisions)
{
    internal List<WorkMileageCandidateEntity> Candidates { get; } = candidates;

    internal static async Task<List<WorkMileageCandidateEntity>> LoadCandidatesAsync(
        PegasusDbContext context, Guid workId, bool ordered, CancellationToken cancellationToken, bool tracked = false)
    {
        var query = context.WorkMileageCandidates.Where(item => item.WorkId == workId);
        if (!tracked) query = query.AsNoTracking();
        if (ordered) query = query.OrderBy(item => item.ObservedAtUtc).ThenBy(item => item.Id);
        var candidates = await query.ToListAsync(cancellationToken);
        candidates.AddRange(context.WorkMileageCandidates.Local.Where(item => item.WorkId == workId
            && !candidates.Exists(previous => previous.Id == item.Id)));
        return candidates;
    }

    internal static async Task<WorkMileageLedger> LoadAsync(
        PegasusDbContext context, Guid workId, CancellationToken cancellationToken)
    {
        var candidates = await LoadCandidatesAsync(context, workId, ordered: false, cancellationToken);
        return await LoadAsync(context, workId, candidates, cancellationToken);
    }

    internal static async Task<WorkMileageLedger> LoadAsync(
        PegasusDbContext context, Guid workId, List<WorkMileageCandidateEntity> candidates, CancellationToken cancellationToken)
    {
        var ids = candidates.Select(item => item.Id).ToArray();
        var decisions = await context.WorkMileageDecisions.AsNoTracking().Where(item => ids.Contains(item.CandidateId))
            .OrderByDescending(item => item.Sequence).ToListAsync(cancellationToken);
        decisions.AddRange(context.WorkMileageDecisions.Local.Where(item => ids.Contains(item.CandidateId)
            && !decisions.Exists(previous => previous.Id == item.Id)));
        return new(context, workId, candidates, decisions);
    }

    internal static async Task<WorkMileageLedger> LoadForIdsAsync(
        PegasusDbContext context, Guid workId, IReadOnlyCollection<Guid> candidateIds, CancellationToken cancellationToken)
    {
        var candidates = await context.WorkMileageCandidates.Where(item => candidateIds.Contains(item.Id))
            .ToListAsync(cancellationToken);
        candidates.AddRange(context.WorkMileageCandidates.Local.Where(item => candidateIds.Contains(item.Id)
            && !candidates.Exists(existing => existing.Id == item.Id)));
        var decisions = await context.WorkMileageDecisions.AsNoTracking().Where(item => candidateIds.Contains(item.CandidateId))
            .OrderByDescending(item => item.Sequence).ToListAsync(cancellationToken);
        decisions.AddRange(context.WorkMileageDecisions.Local.Where(item => candidateIds.Contains(item.CandidateId)
            && !decisions.Exists(existing => existing.Id == item.Id)));
        return new(context, workId, candidates, decisions);
    }

    internal static async Task<WorkMileageLedger> LoadStoredDecisionsAsync(
        PegasusDbContext context, Guid workId, List<WorkMileageCandidateEntity> candidates,
        Guid[] candidateIds, CancellationToken cancellationToken)
    {
        List<WorkMileageDecisionEntity> decisions = candidateIds.Length == 0 ? []
            : await context.WorkMileageDecisions.AsNoTracking()
                .Where(item => candidateIds.Contains(item.CandidateId))
                .OrderByDescending(item => item.Sequence).ToListAsync(cancellationToken);
        return new(context, workId, candidates, decisions);
    }

    internal WorkMileageDecisionEntity? LatestStoredOrLocal(Guid candidateId)
    {
        var stored = decisions.Find(item => item.CandidateId == candidateId);
        var local = context.WorkMileageDecisions.Local.Where(item => item.CandidateId == candidateId)
            .OrderByDescending(item => item.Sequence).FirstOrDefault();
        return local is not null && (stored is null || local.Sequence > stored.Sequence) ? local : stored;
    }

    // Snapshot copies read committed source rows only, in the original query order.
    internal static async Task<WorkMileageLedger> LoadPersistedAsync(
        PegasusDbContext context, Guid workId, CancellationToken cancellationToken)
    {
        var candidates = await context.WorkMileageCandidates.AsNoTracking()
            .Where(item => item.WorkId == workId).ToListAsync(cancellationToken);
        if (candidates.Count == 0) return new(context, workId, candidates, []);
        var ids = candidates.Select(item => item.Id).ToArray();
        var decisions = await context.WorkMileageDecisions.AsNoTracking()
            .Where(item => ids.Contains(item.CandidateId)).ToListAsync(cancellationToken);
        return new(context, workId, candidates, decisions);
    }

    internal List<WorkMileageDecisionEntity> Decisions => decisions;

    // Some decisions are made against a fixed snapshot, even as new rows are staged.
    internal void StageCandidate(WorkMileageCandidateEntity candidate) => context.WorkMileageCandidates.Add(candidate);
    internal void StageDecision(WorkMileageDecisionEntity decision) => context.WorkMileageDecisions.Add(decision);

    internal static WorkMileageCandidate? Rebuild(WorkMileageCandidateEntity row, WorkMileageDecisionEntity decision)
    {
        if (!Enum.TryParse<MileageCandidateSource>(row.SourceKind, out var source)
            || !Enum.TryParse<MileageCandidateQualifier>(row.Qualifier, out var qualifier)
            || !Enum.TryParse<MileageCheckOutcome>(decision.CheckOutcome, out var check)) return null;
        return new(row.Id, source, row.Value, WorkMileageWriter.ParseUnit(row.Unit), row.ObservedAtUtc,
            row.Registration, qualifier, check, row.ArrivedWithInstruction, row.PickOnly);
    }

    internal static bool MatchesAccepted(CaseDataFieldEntity field, VehicleMileageUnit? unit, WorkMileageCandidateEntity row)
    {
        var rowUnit = row.Unit is null && unit == VehicleMileageUnit.Miles
            ? VehicleMileageUnit.Miles : WorkMileageWriter.ParseUnit(row.Unit);
        if (row.PickOnly || !long.TryParse(field.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            || row.Value != value || !WorkMileagePolicy.SameUnit(rowUnit, unit)) return false;
        if (WorkMileageWriter.IsStaffConfirmed(field)) return row.SourceKind == nameof(MileageCandidateSource.Staff);
        return row.SourceIdentity == field.SourceIdentity
            && (row.DataSourceKind is null || row.DataSourceKind == field.SourceKind);
    }

    internal WorkMileageCandidateEntity? FindStanding(CaseDataFieldEntity? field, VehicleMileageUnit? unit)
    {
        if (field is null) return null;
        var matches = Candidates.FindAll(row => MatchesAccepted(field, unit, row));
        if (WorkMileageWriter.IsStaffConfirmed(field))
        {
            return matches.Where(row => Latest(row.Id)?.Decision == "Standing")
                .OrderByDescending(row => Latest(row.Id)!.DecidedAtUtc).FirstOrDefault();
        }
        return matches.FindLast(row => Latest(row.Id) is { } latest && WorkMileageWriter.EligibleForSelection(latest))
            ?? matches.FindLast(static _ => true);
    }

    // A re-read of the picked document represents the same line only when
    // its latest figure and unit are unchanged. A changed figure stays separate.
    internal WorkMileageCandidateEntity? ResolvePickedSource(Guid candidateId)
    {
        var picked = Candidates.Find(item => item.Id == candidateId);
        if (picked is null || picked.SourceKind != nameof(MileageCandidateSource.Document)
            || picked.PickOnly || Latest(picked.Id) is not { Decision: "Replaced", DecisionReason: "ReaderVersionChanged" }) return picked;
        var latest = Candidates.Where(item => !item.PickOnly && item.SourceKind == picked.SourceKind
                && item.SourceIdentity == picked.SourceIdentity && item.PolicyKey == picked.PolicyKey
                && item.DataSourceLabel == picked.DataSourceLabel
                && Latest(item.Id) is { } decision && decision.Decision != "Withdrawn"
                && !(decision.Decision == "Replaced" && decision.DecisionReason == "ReaderVersionChanged"))
            .OrderByDescending(item => Latest(item.Id)!.DecidedAtUtc)
            .ThenByDescending(item => item.ObservedAtUtc).FirstOrDefault();
        return latest is not null && latest.Value == picked.Value
            && WorkMileagePolicy.SameUnit(
                latest.Unit is null ? VehicleMileageUnit.Miles : WorkMileageWriter.ParseUnit(latest.Unit),
                picked.Unit is null ? VehicleMileageUnit.Miles : WorkMileageWriter.ParseUnit(picked.Unit)) ? latest : picked;
    }

    internal WorkMileageDecisionEntity? Latest(Guid candidateId) => decisions
        .Where(item => item.CandidateId == candidateId)
        .OrderByDescending(item => item.Sequence).FirstOrDefault();

    internal void AddCandidate(WorkMileageCandidateEntity candidate)
    {
        context.WorkMileageCandidates.Add(candidate);
        Candidates.Add(candidate);
    }

    internal void AppendNext(Guid candidateId, WorkMileageDecisionEntity decision)
    {
        decision.Id = Guid.NewGuid();
        decision.CandidateId = candidateId;
        decision.Sequence = (Latest(candidateId)?.Sequence ?? 0) + 1;
        context.WorkMileageDecisions.Add(decision);
        decisions.Add(decision);
    }

    internal void RecordEmpty(MileageDecisionReason reason, DateTimeOffset now) =>
        context.WorkMileageEmptyStates.Add(new() { Id = Guid.NewGuid(), WorkId = workId, Reason = reason.ToString(), RecordedAtUtc = now });

    internal static void RecordAtCreation(PegasusDbContext context, CaseDataSnapshotEntity snapshot, DateTimeOffset now,
        string? printedRegistration = null, IReadOnlyList<CreationMileageReading>? readings = null)
    {
        var ledger = new WorkMileageLedger(context, snapshot.WorkId, [], []);
        Guid? pickedId = null;
        var field = CaseDataFieldValues.AcceptedField(snapshot.Fields, CaseDataFieldNames.VehicleMileage);
        var readingIndex = 0;
        foreach (var reading in readings ?? [])
        {
            var occurrence = string.Create(CultureInfo.InvariantCulture, $"pick-only:{readingIndex++}");
            if (string.Equals(occurrence, field?.PolicyKey, StringComparison.Ordinal)) occurrence += ":reading";
            var id = Guid.NewGuid();
            if (reading.Picked) pickedId = id;
            var hasExtractionPolicy = !string.IsNullOrWhiteSpace(snapshot.ExtractionPolicyKey)
                && snapshot.ExtractionPolicyVersion is not null;
            var policyKey = hasExtractionPolicy ? snapshot.ExtractionPolicyKey! : snapshot.CompletenessPolicyKey;
            var policyVersion = hasExtractionPolicy ? snapshot.ExtractionPolicyVersion!.Value : snapshot.CompletenessPolicyVersion;
            ledger.AddCandidate(new()
            {
                Id = id, WorkId = snapshot.WorkId, SourceKind = MileageCandidateSource.Document.ToString(),
                Rank = WorkMileagePolicy.GetRank(MileageCandidateSource.Document),
                SourceIdentity = snapshot.OriginIntakeReceiptId!.Value.ToString("D"),
                DataSourceKind = reading.DataSourceKind, DataSourceLabel = reading.DataSourceLabel,
                Occurrence = occurrence, Value = reading.Value, Unit = reading.Unit.ToString(),
                ObservedAtUtc = snapshot.OriginReceivedAtUtc ?? now, Qualifier = reading.Qualifier.ToString(),
                Registration = reading.PrintedRegistration, ArrivedWithInstruction = true, PickOnly = true,
                PolicyKey = policyKey, PolicyVersion = policyVersion
            });
            ledger.AppendNext(id, new()
            {
                CheckOutcome = MileageCheckOutcome.NotCheckedYet.ToString(), Decision = "Held",
                DecisionReason = MileageDecisionReason.None.ToString(), DecidedAtUtc = now
            });
        }
        if (field is null || !long.TryParse(field.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
        {
            ledger.RecordEmpty(MileageDecisionReason.NoCandidate, now);
            return;
        }
        var registration = CaseDataFieldWriter.Registration(snapshot);
        var unitText = CaseDataFieldValues.Accepted(snapshot.Fields, CaseDataFieldNames.VehicleMileageUnit);
        var unit = string.IsNullOrWhiteSpace(unitText) ? VehicleMileageUnit.Miles : WorkMileageWriter.ParseUnit(unitText);
        var source = WorkMileageWriter.SourceOf(field);
        var observedAt = source == MileageCandidateSource.Document ? snapshot.OriginReceivedAtUtc ?? now : now;
        var candidate = new WorkMileageCandidate(Guid.NewGuid(), source, value, unit, observedAt,
            source == MileageCandidateSource.Document ? printedRegistration
                : source == MileageCandidateSource.PhotoLink ? null : registration,
            source == MileageCandidateSource.Document && value == 0 ? MileageCandidateQualifier.Zero : MileageCandidateQualifier.Reading,
            MileageCheckOutcome.NotCheckedYet, ArrivedWithInstruction: true);
        var decision = WorkMileagePolicy.Decide(new(null, false, false, registration), [candidate],
            static (left, right) => left.Value == right.Value && WorkMileagePolicy.SameUnit(left.Unit, right.Unit));
        var selected = decision.Standing?.Id == candidate.Id;
        ledger.AddCandidate(new()
        {
            Id = candidate.Id, WorkId = snapshot.WorkId, SourceKind = source.ToString(), Rank = WorkMileagePolicy.GetRank(source),
            SourceIdentity = field.SourceIdentity, DataSourceKind = field.SourceKind, DataSourceLabel = field.SourceLabel,
            Occurrence = field.PolicyKey, Value = value, Unit = unit.ToString(),
            ObservedAtUtc = observedAt, Qualifier = candidate.Qualifier.ToString(), Registration = candidate.Registration,
            ArrivedWithInstruction = true, PickedCandidateId = source == MileageCandidateSource.Staff ? pickedId : null,
            PolicyKey = field.PolicyKey, PolicyVersion = field.PolicyVersion
        });
        ledger.AppendNext(candidate.Id, new()
        {
            CheckOutcome = candidate.Check.ToString(),
            Decision = selected ? "Standing" : "Held",
            DecisionReason = pickedId is not null && source == MileageCandidateSource.Staff
                ? MileageDecisionReason.StaffPicked.ToString() : decision.Reason.ToString(), DecidedAtUtc = now
        });
        if (!selected && (unit is not null || value == 0))
        {
            ledger.RecordEmpty(decision.Reason, now);
            var rows = snapshot.Fields.Where(item => item.FieldName is
                (CaseDataFieldNames.VehicleMileage or CaseDataFieldNames.VehicleMileageUnit)).ToArray();
            foreach (var row in rows)
            {
                snapshot.Fields.Remove(row);
            }
        }
    }

    internal static async Task RecordStaffActionAsync(
        PegasusDbContext context, CaseDataSnapshotEntity snapshot,
        Pegasus.Core.Identity.ActionActor actor, string operationKey, DateTimeOffset now, CancellationToken cancellationToken,
        Guid? pickedCandidateId = null)
    {
        var field = CaseDataFieldValues.AcceptedField(snapshot.Fields, CaseDataFieldNames.VehicleMileage);
        var value = field is not null && long.TryParse(field.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
            ? number : (long?)null;
        var unitText = CaseDataFieldValues.Accepted(snapshot.Fields, CaseDataFieldNames.VehicleMileageUnit);
        var unit = value is null ? (VehicleMileageUnit?)null
            : string.IsNullOrWhiteSpace(unitText) ? VehicleMileageUnit.Miles : WorkMileageWriter.ParseUnit(unitText);
        var registration = CaseDataFieldWriter.Registration(snapshot);
        var candidate = new WorkMileageCandidate(Guid.NewGuid(), MileageCandidateSource.Staff, value, unit, now,
            registration, value is null ? MileageCandidateQualifier.Blank : MileageCandidateQualifier.Reading,
            MileageCheckOutcome.NotCheckedYet);
        MotMileageRangeCheck? staffCheck = null;
        Guid? checkedObservationId = null;
        var unavailable = false;
        if (registration is not null && MotMileagePackage.IsCheckable(candidate, registration, offered: false))
        {
            var (observation, any) = await WorkMileageHistory.FindAsync(context, snapshot.Work.CaseId, registration, cancellationToken);
            unavailable = observation is null && any;
            if (observation is not null)
            {
                var lookup = WorkMileageHistory.Read(observation);
                staffCheck = MotMileagePackage.Check(lookup.MotTests, candidate, lookup.FirstRegisteredOn);
                checkedObservationId = observation.Id;
                candidate = candidate with { Check = MotMileagePackage.CheckOutcome(staffCheck.Outcome) };
            }
            else if (unavailable)
            {
                candidate = candidate with { Check = MileageCheckOutcome.CannotCheck };
            }
        }
        var result = WorkMileagePolicy.Decide(new(null, false, false, registration, StaffAction: true),
            [candidate], static (left, right) => left.Value == right.Value && WorkMileagePolicy.SameUnit(left.Unit, right.Unit));
        var ledger = await LoadAsync(context, snapshot.WorkId, cancellationToken);
        foreach (var existing in ledger.Candidates)
        {
            var id = existing.Id;
            var last = ledger.Latest(id);
            if (last?.Decision != "Standing"
                && !(existing.SourceKind == nameof(MileageCandidateSource.Staff) && last?.Decision == "Held")) continue;
            ledger.AppendNext(id, new()
            {
                CheckOutcome = last.CheckOutcome,
                CheckReason = last.CheckReason, CheckVerdict = last.CheckVerdict,
                FloorMiles = last.FloorMiles, CeilingMiles = last.CeilingMiles,
                ObservationId = last.ObservationId, Decision = "Replaced",
                DecisionReason = value is null ? MileageDecisionReason.StaffCleared.ToString() : MileageDecisionReason.StaffValue.ToString(),
                DecidedAtUtc = now
            });
        }
        if (value is null)
        {
            ledger.RecordEmpty(MileageDecisionReason.StaffCleared, now);
        }
        ledger.AddCandidate(new()
        {
            Id = candidate.Id, WorkId = snapshot.WorkId, SourceKind = candidate.Source.ToString(), Rank = 1,
            SourceIdentity = actor.SubjectId, Occurrence = operationKey, Value = value, Unit = unit?.ToString(),
            ObservedAtUtc = now, Qualifier = candidate.Qualifier.ToString(), Registration = registration,
            PickedCandidateId = pickedCandidateId,
            PolicyKey = CaseDataPolicy.EditPolicyKey, PolicyVersion = CaseDataPolicy.EditPolicyVersion
        });
        ledger.AppendNext(candidate.Id, new()
        {
            CheckOutcome = candidate.Check.ToString(),
            CheckVerdict = unavailable ? MotMileageRangeOutcome.CannotCheck.ToString() : staffCheck?.Outcome.ToString(),
            CheckReason = unavailable ? MileageDecisionReason.LookupUnavailable.ToString() : staffCheck?.Reason.ToString(),
            FloorMiles = staffCheck?.FloorMiles, CeilingMiles = staffCheck?.CeilingMiles, ObservationId = checkedObservationId,
            Decision = value is null ? "Held" : "Standing",
            DecisionReason = value is null ? MileageDecisionReason.StaffCleared.ToString()
                : pickedCandidateId is not null ? MileageDecisionReason.StaffPicked.ToString() : result.Reason.ToString(),
            DecidedAtUtc = now
        });
    }
}
