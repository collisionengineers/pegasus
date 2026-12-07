using CollisionEngineers.MotMileage;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.PhotoCapture;
using Pegasus.Core.Reports;
using Pegasus.Core.Vehicle;

namespace Pegasus.Infrastructure.Persistence;

internal sealed record WorkMileageOffer(
    MileageCandidateSource Source,
    long? Value,
    VehicleMileageUnit? Unit,
    string SourceKind,
    string SourceIdentity,
    string SourceLabel,
    string PolicyKey,
    int PolicyVersion,
    DateTimeOffset ObservedAtUtc,
    string? Registration,
    bool ArrivedWithInstruction = false,
    string? OriginalUnitText = null,
    DateTimeOffset? RecordedAtUtc = null,
    MileageCandidateQualifier Qualifier = MileageCandidateQualifier.Reading,
    string? RawText = null,
    MileageCheckOutcome Check = MileageCheckOutcome.NotCheckedYet,
    string? CheckReason = null,
    Guid? ObservationId = null,
    string? ReaderVersion = null,
    string? CheckVerdict = null,
    long? FloorMiles = null,
    long? CeilingMiles = null,
    string? ReadingDateSource = null);

/// <summary>Records a source occurrence and applies the Core decision on its work.</summary>
internal static class WorkMileageWriter
{
    public static void RecordAtCreation(PegasusDbContext context, CaseDataSnapshotEntity snapshot, DateTimeOffset now,
        string? printedRegistration = null)
    {
        var field = CaseDataFieldValues.AcceptedField(snapshot.Fields, CaseDataFieldNames.VehicleMileage);
        if (field is null || !long.TryParse(field.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
        {
            RecordEmpty(context, snapshot.WorkId, MileageDecisionReason.NoCandidate, now);
            return;
        }
        var registration = CaseDataFieldWriter.Registration(snapshot);
        var unitText = CaseDataFieldValues.Accepted(snapshot.Fields, CaseDataFieldNames.VehicleMileageUnit);
        var unit = string.IsNullOrWhiteSpace(unitText) ? VehicleMileageUnit.Miles : ParseUnit(unitText);
        var source = SourceOf(field);
        var observedAt = source == MileageCandidateSource.Document ? snapshot.OriginReceivedAtUtc ?? now : now;
        var candidate = new WorkMileageCandidate(Guid.NewGuid(), source, value, unit, observedAt,
            source == MileageCandidateSource.Document ? printedRegistration
                : source == MileageCandidateSource.PhotoLink ? null : registration,
            source == MileageCandidateSource.Document && value == 0 ? MileageCandidateQualifier.Zero : MileageCandidateQualifier.Reading,
            MileageCheckOutcome.NotCheckedYet, ArrivedWithInstruction: true);
        var decision = WorkMileagePolicy.Decide(new(null, false, false, registration), [candidate],
            static (left, right) => left.Value == right.Value && left.Unit == right.Unit);
        var selected = decision.Standing?.Id == candidate.Id;
        context.WorkMileageCandidates.Add(new()
        {
            Id = candidate.Id, WorkId = snapshot.WorkId, SourceKind = source.ToString(), Rank = WorkMileagePolicy.GetRank(source),
            SourceIdentity = field.SourceIdentity, DataSourceKind = field.SourceKind, DataSourceLabel = field.SourceLabel,
            Occurrence = field.PolicyKey, Value = value, Unit = unit.ToString(),
            ObservedAtUtc = observedAt, Qualifier = candidate.Qualifier.ToString(), Registration = candidate.Registration,
            ArrivedWithInstruction = true, PolicyKey = field.PolicyKey, PolicyVersion = field.PolicyVersion
        });
        context.WorkMileageDecisions.Add(new()
        {
            Id = Guid.NewGuid(), CandidateId = candidate.Id, Sequence = 1, CheckOutcome = candidate.Check.ToString(),
            Decision = selected ? "Standing" : "Held", DecisionReason = decision.Reason.ToString(), DecidedAtUtc = now
        });
        if (!selected && (unit is not null || value == 0))
        {
            RecordEmpty(context, snapshot.WorkId, decision.Reason, now);
            var rows = snapshot.Fields.Where(item => item.FieldName is
                (CaseDataFieldNames.VehicleMileage or CaseDataFieldNames.VehicleMileageUnit)).ToArray();
            foreach (var row in rows)
            {
                snapshot.Fields.Remove(row);
            }
        }
    }

    public static async Task RecordStaffActionAsync(
        PegasusDbContext context, CaseDataSnapshotEntity snapshot,
        Pegasus.Core.Identity.ActionActor actor, string operationKey, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var field = CaseDataFieldValues.AcceptedField(snapshot.Fields, CaseDataFieldNames.VehicleMileage);
        var value = field is not null && long.TryParse(field.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
            ? number : (long?)null;
        var unitText = CaseDataFieldValues.Accepted(snapshot.Fields, CaseDataFieldNames.VehicleMileageUnit);
        var unit = value is null ? (VehicleMileageUnit?)null
            : string.IsNullOrWhiteSpace(unitText) ? VehicleMileageUnit.Miles : ParseUnit(unitText);
        var registration = CaseDataFieldWriter.Registration(snapshot);
        var candidate = new WorkMileageCandidate(Guid.NewGuid(), MileageCandidateSource.Staff, value, unit, now,
            registration, value is null ? MileageCandidateQualifier.Blank : MileageCandidateQualifier.Reading,
            MileageCheckOutcome.NotCheckedYet);
        MotMileageRangeCheck? staffCheck = null;
        Guid? checkedObservationId = null;
        var unavailable = false;
        if (value is >= 0 && unit is not null && registration is not null)
        {
            var (observation, any) = await WorkMileageHistory.FindAsync(context, snapshot.Work.CaseId, registration, cancellationToken);
            unavailable = observation is null && any;
            if (observation is not null)
            {
                var lookup = WorkMileageHistory.Read(observation);
                staffCheck = MotMileagePackage.Check(lookup.MotTests, candidate, lookup.FirstRegisteredOn);
                checkedObservationId = observation.Id;
                candidate = candidate with { Check = staffCheck.Outcome switch
                {
                    MotMileageRangeOutcome.Passed => MileageCheckOutcome.Passed,
                    MotMileageRangeOutcome.FailedLow or MotMileageRangeOutcome.FailedHigh => MileageCheckOutcome.Failed,
                    _ => MileageCheckOutcome.CannotCheck
                } };
            }
            else if (unavailable)
            {
                candidate = candidate with { Check = MileageCheckOutcome.CannotCheck };
            }
        }
        var result = WorkMileagePolicy.Decide(new(null, false, false, registration, StaffAction: true),
            [candidate], static (left, right) => left.Value == right.Value && left.Unit == right.Unit);
        var existing = await context.WorkMileageCandidates.AsNoTracking().Where(item => item.WorkId == snapshot.WorkId)
            .Select(item => item.Id).ToListAsync(cancellationToken);
        existing.AddRange(context.WorkMileageCandidates.Local.Where(item => item.WorkId == snapshot.WorkId
            && !existing.Contains(item.Id)).Select(item => item.Id));
        var decisions = await context.WorkMileageDecisions.AsNoTracking().Where(item => existing.Contains(item.CandidateId))
            .OrderByDescending(item => item.Sequence).ToListAsync(cancellationToken);
        decisions.AddRange(context.WorkMileageDecisions.Local.Where(item => existing.Contains(item.CandidateId)
            && !decisions.Exists(previous => previous.Id == item.Id)));
        foreach (var id in existing)
        {
            var last = decisions.Where(item => item.CandidateId == id).OrderByDescending(item => item.Sequence).FirstOrDefault();
            if (last?.Decision != "Standing") continue;
            context.WorkMileageDecisions.Add(new()
            {
                Id = Guid.NewGuid(), CandidateId = id, Sequence = last.Sequence + 1, CheckOutcome = last.CheckOutcome,
                CheckReason = last.CheckReason, CheckVerdict = last.CheckVerdict,
                FloorMiles = last.FloorMiles, CeilingMiles = last.CeilingMiles,
                ObservationId = last.ObservationId, Decision = "Replaced",
                DecisionReason = value is null ? MileageDecisionReason.StaffCleared.ToString() : MileageDecisionReason.StaffValue.ToString(),
                DecidedAtUtc = now
            });
        }
        if (value is null)
        {
            RecordEmpty(context, snapshot.WorkId, MileageDecisionReason.StaffCleared, now);
        }
        context.WorkMileageCandidates.Add(new()
        {
            Id = candidate.Id, WorkId = snapshot.WorkId, SourceKind = candidate.Source.ToString(), Rank = 1,
            SourceIdentity = actor.SubjectId, Occurrence = operationKey, Value = value, Unit = unit?.ToString(),
            ObservedAtUtc = now, Qualifier = candidate.Qualifier.ToString(), Registration = registration,
            PolicyKey = CaseDataPolicy.EditPolicyKey, PolicyVersion = CaseDataPolicy.EditPolicyVersion
        });
        context.WorkMileageDecisions.Add(new()
        {
            Id = Guid.NewGuid(), CandidateId = candidate.Id, Sequence = 1, CheckOutcome = candidate.Check.ToString(),
            CheckVerdict = unavailable ? MotMileageRangeOutcome.CannotCheck.ToString() : staffCheck?.Outcome.ToString(),
            CheckReason = unavailable ? MileageDecisionReason.LookupUnavailable.ToString() : staffCheck?.Reason.ToString(),
            FloorMiles = staffCheck?.FloorMiles, CeilingMiles = staffCheck?.CeilingMiles, ObservationId = checkedObservationId,
            Decision = value is null ? "Held" : "Standing",
            DecisionReason = value is null ? MileageDecisionReason.StaffCleared.ToString() : result.Reason.ToString(),
            DecidedAtUtc = now
        });
    }

    public static async Task<bool> OfferAsync(
        PegasusDbContext context,
        Guid caseId,
        Guid workId,
        List<CaseDataFieldEntity> fields,
        WorkMileageOffer offer,
        CancellationToken cancellationToken,
        Guid? reconsiderCandidateId = null,
        bool treatAsUnsent = false,
        VehicleLookupResult? offeredLookup = null,
        Guid? offeredObservationId = null)
    {
        var occurrence = offer.Source == MileageCandidateSource.PhotoLink
            ? string.Create(CultureInfo.InvariantCulture, $"{offer.PolicyKey}:{offer.Value}:{offer.Unit}")
            : offer.ReaderVersion is not null ? $"{offer.PolicyKey}:{offer.ReaderVersion}" : offer.PolicyKey;
        var existing = reconsiderCandidateId is null &&
            (context.WorkMileageCandidates.Local.Any(item => item.WorkId == workId && item.SourceKind == offer.Source.ToString()
                && item.SourceIdentity == offer.SourceIdentity && item.Occurrence == occurrence)
            || await context.WorkMileageCandidates.AnyAsync(
                item => item.WorkId == workId && item.SourceKind == offer.Source.ToString()
                    && item.SourceIdentity == offer.SourceIdentity && item.Occurrence == occurrence,
                cancellationToken));
        if (existing)
        {
            return false;
        }

        var registration = EfVehicleWorkflowStore.CurrentRegistration(
            fields.Where(item => item.FieldName == CaseDataFieldNames.VehicleRegistration)
                .Select(item => (item.ValueKind, item.Value)));
        var candidate = new WorkMileageCandidate(
            reconsiderCandidateId ?? Guid.NewGuid(), offer.Source, offer.Value, offer.Unit, offer.ObservedAtUtc,
            offer.Registration, offer.Value == 0 && offer.Source == MileageCandidateSource.Document
                ? MileageCandidateQualifier.Zero : offer.Qualifier,
            offer.Check, offer.ArrivedWithInstruction);
        decimal? ownMilesPerDay = null;
        VehicleLookupResult? lookup = null;
        Guid? lookupId = null;
        var anyLookup = false;
        if (offeredLookup is not null && WorkMileageHistory.Available(offeredLookup)
            && string.Equals(registration, offeredLookup.Registration, StringComparison.Ordinal))
        {
            lookup = offeredLookup;
            lookupId = offeredObservationId;
            anyLookup = true;
        }
        else if (registration is not null)
        {
            var (latest, any) = await WorkMileageHistory.FindAsync(context, caseId, registration, cancellationToken);
            anyLookup = any;
            if (latest is not null)
            {
                lookup = WorkMileageHistory.Read(latest);
                lookupId = latest.Id;
            }
        }
        if (lookup is not null)
        {
            var estimate = MotMileagePackage.Estimate(lookup.MotTests,
                DateOnly.FromDateTime(lookup.RetrievedAtUtc.UtcDateTime), lookup.FirstRegisteredOn);
            ownMilesPerDay = MotMileagePlausibilityPolicy.OwnMilesPerDay(estimate);
        }
        if (candidate.Source is MileageCandidateSource.Document or MileageCandidateSource.Dashboard or MileageCandidateSource.UnlabelledPhoto or MileageCandidateSource.PhotoLink
            && candidate.Value is > 0 && candidate.Unit is not null && candidate.Qualifier == MileageCandidateQualifier.Reading
            && offer.Check == MileageCheckOutcome.NotCheckedYet && registration is not null
            && (string.IsNullOrWhiteSpace(candidate.Registration)
                || string.Equals(string.Concat(candidate.Registration.Where(char.IsAsciiLetterOrDigit)).ToUpperInvariant(),
                    registration, StringComparison.Ordinal)))
        {
            if (lookup is null && anyLookup)
            {
                candidate = candidate with { Check = MileageCheckOutcome.CannotCheck };
                offer = offer with { Check = MileageCheckOutcome.CannotCheck,
                    CheckReason = MileageDecisionReason.LookupUnavailable.ToString(),
                    CheckVerdict = MotMileageRangeOutcome.CannotCheck.ToString() };
            }
            else if (lookup is not null)
            {
                var result = MotMileagePackage.Check(lookup.MotTests, candidate, lookup.FirstRegisteredOn);
                var check = result.Outcome switch
                {
                    MotMileageRangeOutcome.Passed => MileageCheckOutcome.Passed,
                    MotMileageRangeOutcome.FailedLow or MotMileageRangeOutcome.FailedHigh => MileageCheckOutcome.Failed,
                    _ => MileageCheckOutcome.CannotCheck
                };
                candidate = candidate with { Check = check };
                offer = offer with { Check = check, CheckReason = result.Reason.ToString(),
                    CheckVerdict = result.Outcome.ToString(), FloorMiles = result.FloorMiles,
                    CeilingMiles = result.CeilingMiles, ObservationId = lookupId };
            }
        }
        var field = CaseDataFieldValues.AcceptedField(fields, CaseDataFieldNames.VehicleMileage);
        var unit = CaseDataFieldValues.Accepted(fields, CaseDataFieldNames.VehicleMileageUnit);
        var standing = field is not null
            && long.TryParse(field.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                ? new WorkMileageCandidate(Guid.Empty, SourceOf(field), value,
                    string.IsNullOrWhiteSpace(unit) ? VehicleMileageUnit.Miles : ParseUnit(unit),
                    offer.ObservedAtUtc, SourceOf(field) == MileageCandidateSource.PhotoLink ? null : registration,
                    MileageCandidateQualifier.Reading, MileageCheckOutcome.NotCheckedYet)
                : null;
        var hadStanding = standing is not null;
        var sent = !treatAsUnsent && await WorkMileageSentBoundary.HasSentReportAsync(context, caseId, workId, cancellationToken);
        var savedCandidates = await context.WorkMileageCandidates.AsNoTracking()
            .Where(item => item.WorkId == workId)
            .OrderBy(item => item.ObservedAtUtc).ThenBy(item => item.Id)
            .ToListAsync(cancellationToken);
        savedCandidates.AddRange(context.WorkMileageCandidates.Local.Where(item => item.WorkId == workId
            && !savedCandidates.Exists(existingCandidate => existingCandidate.Id == item.Id)));
        // Preserve an unmatched current row when another source arrives. Only a
        // work with no candidate records is a pre-ladder work under D14.
        if (field is not null && standing is not null
            && !savedCandidates.Any(item => item.SourceIdentity == field.SourceIdentity
                && item.Value == standing.Value && (item.DataSourceKind is null || item.DataSourceKind == field.SourceKind)))
        {
            var local = context.WorkMileageCandidates.Local.FirstOrDefault(item => item.WorkId == workId
                && item.SourceIdentity == field.SourceIdentity && item.Value == standing.Value
                && (item.DataSourceKind is null || item.DataSourceKind == field.SourceKind));
            if (local is null)
            {
                var sourceTime = await ExistingSourceTimeAsync(context, workId, field, offer.RecordedAtUtc ?? offer.ObservedAtUtc, cancellationToken);
                local = new WorkMileageCandidateEntity
                {
                    Id = Guid.NewGuid(), WorkId = workId, SourceKind = standing.Source.ToString(),
                    Rank = WorkMileagePolicy.GetRank(standing.Source), SourceIdentity = field.SourceIdentity,
                    DataSourceKind = field.SourceKind, DataSourceLabel = field.SourceLabel,
                    Occurrence = string.Create(CultureInfo.InvariantCulture, $"{(savedCandidates.Count == 0 ? "legacy-protected" : "unmatched")}:{standing.Value}:{standing.Unit}"),
                    Value = standing.Value, Unit = standing.Unit?.ToString(),
                    ObservedAtUtc = sourceTime, Qualifier = MileageCandidateQualifier.Reading.ToString(),
                    Registration = standing.Source is MileageCandidateSource.Document or MileageCandidateSource.PhotoLink
                        ? null : registration,
                    PolicyKey = field.PolicyKey, PolicyVersion = field.PolicyVersion
                };
                context.WorkMileageCandidates.Add(local);
                context.WorkMileageDecisions.Add(new()
                {
                    Id = Guid.NewGuid(), CandidateId = local.Id, Sequence = 1,
                    CheckOutcome = MileageCheckOutcome.NotCheckedYet.ToString(), Decision = "Standing",
                    DecidedAtUtc = offer.RecordedAtUtc ?? offer.ObservedAtUtc
                });
            }
            savedCandidates.Add(local);
        }
        var ids = savedCandidates.Select(item => item.Id).ToArray();
        var outcomes = await context.WorkMileageDecisions.AsNoTracking()
            .Where(item => ids.Contains(item.CandidateId))
            .OrderByDescending(item => item.Sequence)
            .ToListAsync(cancellationToken);
        outcomes.AddRange(context.WorkMileageDecisions.Local.Where(item => ids.Contains(item.CandidateId)
            && !outcomes.Exists(existingOutcome => existingOutcome.Id == item.Id)));
        outcomes.Sort((left, right) => right.Sequence.CompareTo(left.Sequence));
        var all = new List<WorkMileageCandidate>();
        foreach (var saved in savedCandidates)
        {
            var latest = outcomes.Find(item => item.CandidateId == saved.Id);
            if (latest is null || !EligibleForSelection(latest)
                || !Enum.TryParse<MileageCandidateSource>(saved.SourceKind, out var source)
                || !Enum.TryParse<MileageCandidateQualifier>(saved.Qualifier, out var qualifier)
                || !Enum.TryParse<MileageCheckOutcome>(latest?.CheckOutcome, out var check))
            {
                continue;
            }
            var savedUnit = ParseUnit(saved.Unit);
            all.Add(new(saved.Id, source, saved.Value, savedUnit, saved.ObservedAtUtc,
                saved.Registration, qualifier, check, saved.ArrivedWithInstruction));
        }
        if (field is not null && standing is not null)
        {
            var matches = savedCandidates.FindAll(item => item.SourceIdentity == field.SourceIdentity
                && item.Value == standing.Value && (item.DataSourceKind is null || item.DataSourceKind == field.SourceKind));
            var retained = matches.FindLast(item => all.Exists(eligible => eligible.Id == item.Id))
                ?? matches.FindLast(static _ => true);
            if (retained is not null)
            {
                standing = all.Find(item => item.Id == retained.Id);
            }
        }
        var staffUnitField = fields.SingleOrDefault(item => item.FieldName == CaseDataFieldNames.VehicleMileageUnit
            && IsStaffConfirmed(item));
        var staffUnit = ParseUnit(staffUnitField?.Value);
        var superseded = offer.ReaderVersion is null || sent || (staffUnit is not null && candidate.Unit != staffUnit)
            ? Array.Empty<WorkMileageCandidateEntity>()
            : savedCandidates.Where(item => item.SourceKind == nameof(MileageCandidateSource.Document)
                && item.SourceIdentity == offer.SourceIdentity && item.PolicyKey == offer.PolicyKey
                && item.Occurrence != occurrence).ToArray();
        if (superseded.Length > 0)
        {
            var supersededIds = superseded.Select(item => item.Id).ToHashSet();
            all.RemoveAll(item => supersededIds.Contains(item.Id));
            if (standing is not null && supersededIds.Contains(standing.Id))
            {
                standing = null;
            }
            foreach (var earlier in superseded)
            {
                var last = outcomes.Find(item => item.CandidateId == earlier.Id);
                if (last?.Decision == "Replaced")
                {
                    continue;
                }
                context.WorkMileageDecisions.Add(new()
                {
                    Id = Guid.NewGuid(), CandidateId = earlier.Id, Sequence = (last?.Sequence ?? 0) + 1,
                    CheckOutcome = last?.CheckOutcome ?? MileageCheckOutcome.NotCheckedYet.ToString(),
                    Decision = "Replaced", DecisionReason = "ReaderVersionChanged",
                    DecidedAtUtc = offer.RecordedAtUtc ?? offer.ObservedAtUtc
                });
            }
        }
        if (reconsiderCandidateId is not null) all.RemoveAll(item => item.Id == reconsiderCandidateId);
        all.Add(candidate);
        var staffCleared = fields.Any(item => item.FieldName == CaseDataFieldNames.VehicleMileage
            && IsStaffConfirmed(item) && CaseDataFieldValues.IsCleared(item));
        var protectedStanding = standing is not null && savedCandidates.Exists(item => item.Id == standing!.Id
            && item.Occurrence.StartsWith("legacy-protected:", StringComparison.Ordinal));
        var state = new WorkMileageState(standing, staffCleared, sent, registration,
            StaffUnit: staffUnit, ProtectStandingFromCheck: protectedStanding);
        var decision = WorkMileagePolicy.Decide(state, all, (left, right) =>
            MotMileagePackage.Agrees(left, right, ownMilesPerDay));
        var selected = decision.Standing?.Id == candidate.Id;
        var conflictingPhotos = candidate.Source is MileageCandidateSource.Dashboard
            || (candidate.Source == MileageCandidateSource.UnlabelledPhoto
                && candidate.Check == MileageCheckOutcome.Passed && candidate.Unit is not null)
            ? all.Where(item => item.Id != candidate.Id && item.Source == candidate.Source
                && item.Value is > 0 && candidate.Value is > 0
                && string.Equals(item.Registration, candidate.Registration, StringComparison.OrdinalIgnoreCase)
                && (item.Source != MileageCandidateSource.UnlabelledPhoto
                    || (item.Check == MileageCheckOutcome.Passed && item.Unit is not null))
                && !MotMileagePackage.Agrees(item, candidate, ownMilesPerDay)).ToArray()
            : [];
        if (reconsiderCandidateId is null) context.WorkMileageCandidates.Add(new()
        {
            Id = candidate.Id,
            WorkId = workId,
            SourceKind = candidate.Source.ToString(),
            Rank = WorkMileagePolicy.GetRank(candidate.Source),
            SourceIdentity = offer.SourceIdentity,
            DataSourceKind = offer.SourceKind,
            DataSourceLabel = offer.SourceLabel,
            Occurrence = occurrence,
            Value = candidate.Value,
            Unit = candidate.Unit?.ToString(),
            RawText = offer.RawText,
            ObservedAtUtc = candidate.ObservedAt,
            ReadingDateSource = offer.ReadingDateSource,
            Qualifier = candidate.Qualifier.ToString(),
            Registration = candidate.Registration,
            ArrivedWithInstruction = candidate.ArrivedWithInstruction,
            PolicyKey = offer.PolicyKey,
            PolicyVersion = offer.PolicyVersion
        });
        context.WorkMileageDecisions.Add(new()
        {
            Id = Guid.NewGuid(), CandidateId = candidate.Id,
            Sequence = (outcomes.Find(item => item.CandidateId == candidate.Id)?.Sequence ?? 0) + 1,
            CheckOutcome = candidate.Check.ToString(),
            CheckReason = offer.CheckReason,
            CheckVerdict = offer.CheckVerdict,
            FloorMiles = offer.FloorMiles,
            CeilingMiles = offer.CeilingMiles,
            ObservationId = offer.ObservationId,
            Decision = sent ? "RecordedAfterReportSent" : selected ? "Standing" : "Held",
            DecisionReason = conflictingPhotos.Length > 0 ? MileageDecisionReason.ConflictingReadings.ToString() : decision.Reason.ToString(),
            DecidedAtUtc = offer.RecordedAtUtc ?? offer.ObservedAtUtc
        });
        foreach (var conflicting in conflictingPhotos)
        {
            var previous = outcomes.Find(item => item.CandidateId == conflicting.Id);
            if (previous is null || previous.Decision == "RecordedAfterReportSent") continue;
            context.WorkMileageDecisions.Add(new()
            {
                Id = Guid.NewGuid(), CandidateId = conflicting.Id, Sequence = previous.Sequence + 1,
                CheckOutcome = previous.CheckOutcome, CheckReason = previous.CheckReason,
                CheckVerdict = previous.CheckVerdict, FloorMiles = previous.FloorMiles,
                CeilingMiles = previous.CeilingMiles, ObservationId = previous.ObservationId,
                Decision = "Held", DecisionReason = MileageDecisionReason.ConflictingReadings.ToString(),
                DecidedAtUtc = offer.RecordedAtUtc ?? offer.ObservedAtUtc
            });
        }
        // The policy may select a retained dashboard reading when it resolves
        // a conflict. Apply that reading with its own provenance, not the
        // provenance of the arrival that caused the re-evaluation.
        if (!selected && decision.Standing is { } chosen && chosen.Id != standing?.Id)
        {
            var retained = savedCandidates.Find(item => item.Id == chosen.Id);
            if (retained is not null && retained.DataSourceKind is not null && retained.DataSourceLabel is not null
                && chosen.Value is not null && chosen.Unit is not null)
            {
                var last = outcomes.Find(item => item.CandidateId == chosen.Id);
                context.WorkMileageDecisions.Add(new()
                {
                    Id = Guid.NewGuid(), CandidateId = chosen.Id, Sequence = (last?.Sequence ?? 0) + 1,
                    CheckOutcome = chosen.Check.ToString(), Decision = "Standing",
                    DecisionReason = decision.Reason.ToString(), DecidedAtUtc = offer.RecordedAtUtc ?? offer.ObservedAtUtc
                });
                offer = offer with
                {
                    Value = chosen.Value, Unit = chosen.Unit, OriginalUnitText = null,
                    SourceKind = retained.DataSourceKind, SourceIdentity = retained.SourceIdentity,
                    SourceLabel = retained.DataSourceLabel, PolicyKey = retained.PolicyKey, PolicyVersion = retained.PolicyVersion
                };
                selected = true;
            }
        }
        if (!selected)
        {
            if (decision.Standing is null)
            {
                RecordEmpty(context, workId, decision.Reason, offer.RecordedAtUtc ?? offer.ObservedAtUtc);
                if (hadStanding && !sent && !staffCleared)
                {
                    ClearSystem(CaseDataFieldNames.VehicleMileage, CaseDataCodes.Integer);
                    ClearSystem(CaseDataFieldNames.VehicleMileageUnit, CaseDataCodes.Text);
                    await EfCaseReportGenerationStore.MarkWorkStaleAsync(context, caseId, workId,
                        CaseReportStaleReasons.AssessmentFactsChanged, offer.RecordedAtUtc ?? offer.ObservedAtUtc, cancellationToken);
                    return true;
                }
            }
            return false;
        }
        if (standing is { Id: var previousId } && previousId != Guid.Empty && previousId != decision.Standing?.Id
            && !conflictingPhotos.Any(item => item.Id == previousId))
        {
            context.WorkMileageDecisions.Add(new()
            {
                Id = Guid.NewGuid(), CandidateId = previousId,
                Sequence = (outcomes.Find(item => item.CandidateId == previousId)?.Sequence ?? 0) + 1,
                CheckOutcome = standing.Check.ToString(),
                Decision = "Replaced", DecisionReason = MileageDecisionReason.LowerRank.ToString(),
                DecidedAtUtc = offer.RecordedAtUtc ?? offer.ObservedAtUtc
            });
        }

        Set(CaseDataFieldNames.VehicleMileage, CaseDataCodes.Integer, offer.Value!.Value.ToString(CultureInfo.InvariantCulture));
        Set(CaseDataFieldNames.VehicleMileageUnit, CaseDataCodes.Text, offer.OriginalUnitText ?? offer.Unit!.Value.ToString());
        return true;

        void ClearSystem(string name, string type)
        {
            var confirmed = fields.SingleOrDefault(item => item.FieldName == name && item.ValueKind == CaseDataCodes.Confirmed);
            if (name == CaseDataFieldNames.VehicleMileageUnit && confirmed is not null && IsStaffConfirmed(confirmed))
            {
                return;
            }
            if (confirmed is null)
            {
                confirmed = new CaseDataFieldEntity
                {
                    WorkId = workId, FieldName = name, ValueKind = CaseDataCodes.Confirmed,
                    ValueType = type, Value = string.Empty, SourceKind = offer.SourceKind,
                    SourceIdentity = offer.SourceIdentity, SourceLabel = offer.SourceLabel,
                    PolicyKey = offer.PolicyKey, PolicyVersion = offer.PolicyVersion,
                    ConfirmedByActor = "system:mileage-ladder", ConfirmedAtUtc = offer.RecordedAtUtc ?? offer.ObservedAtUtc
                };
                context.CaseDataFields.Add(confirmed);
                if (!fields.Contains(confirmed)) fields.Add(confirmed);
                return;
            }
            confirmed.Value = string.Empty;
            confirmed.SourceKind = offer.SourceKind;
            confirmed.SourceIdentity = offer.SourceIdentity;
            confirmed.SourceLabel = offer.SourceLabel;
            confirmed.PolicyKey = offer.PolicyKey;
            confirmed.PolicyVersion = offer.PolicyVersion;
            confirmed.ConfirmedByActor = "system:mileage-ladder";
            confirmed.ConfirmedAtUtc = offer.RecordedAtUtc ?? offer.ObservedAtUtc;
        }

        void Set(string name, string type, string newValue)
        {
            var confirmed = fields.SingleOrDefault(item => item.FieldName == name && item.ValueKind == CaseDataCodes.Confirmed);
            if (confirmed is not null)
            {
                if (IsStaffConfirmed(confirmed))
                {
                    return;
                }
                // A system-sourced confirmed row can stand above its old fact.
                // Replace it in place: the Worker cannot delete Case-data rows.
                confirmed.Value = newValue;
                confirmed.ValueType = type;
                confirmed.SourceKind = offer.SourceKind;
                confirmed.SourceIdentity = offer.SourceIdentity;
                confirmed.SourceLabel = offer.SourceLabel;
                confirmed.PolicyKey = offer.PolicyKey;
                confirmed.PolicyVersion = offer.PolicyVersion;
                confirmed.ConfirmedByActor = "system:mileage-ladder";
                confirmed.ConfirmedAtUtc = offer.RecordedAtUtc ?? offer.ObservedAtUtc;
                return;
            }
            var fact = fields.SingleOrDefault(item => item.FieldName == name && item.ValueKind == CaseDataCodes.Fact);
            if (fact is null)
            {
                fact = new CaseDataFieldEntity
                {
                    WorkId = workId, FieldName = name, ValueKind = CaseDataCodes.Fact,
                    ValueType = type, Value = newValue, SourceKind = offer.SourceKind,
                    SourceIdentity = offer.SourceIdentity, SourceLabel = offer.SourceLabel,
                    PolicyKey = offer.PolicyKey, PolicyVersion = offer.PolicyVersion
                };
                context.CaseDataFields.Add(fact);
                if (!fields.Contains(fact)) fields.Add(fact);
                return;
            }
            fact.Value = newValue;
            fact.ValueType = type;
            fact.SourceKind = offer.SourceKind;
            fact.SourceIdentity = offer.SourceIdentity;
            fact.SourceLabel = offer.SourceLabel;
            fact.PolicyKey = offer.PolicyKey;
            fact.PolicyVersion = offer.PolicyVersion;
        }
    }

    internal static async Task<bool> ReconsiderAsync(
        PegasusDbContext context, Guid caseId, Guid workId, List<CaseDataFieldEntity> fields,
        IReadOnlyCollection<Guid> candidateIds, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (candidateIds.Count == 0) return false;
        var candidates = await context.WorkMileageCandidates.Where(item => candidateIds.Contains(item.Id))
            .ToListAsync(cancellationToken);
        candidates.AddRange(context.WorkMileageCandidates.Local.Where(item => candidateIds.Contains(item.Id)
            && !candidates.Exists(existing => existing.Id == item.Id)));
        var decisions = await context.WorkMileageDecisions.AsNoTracking().Where(item => candidateIds.Contains(item.CandidateId))
            .OrderByDescending(item => item.Sequence).ToListAsync(cancellationToken);
        decisions.AddRange(context.WorkMileageDecisions.Local.Where(item => candidateIds.Contains(item.CandidateId)
            && !decisions.Exists(existing => existing.Id == item.Id)));
        var changed = false;
        foreach (var item in candidates.OrderBy(item => item.ObservedAtUtc))
        {
            var last = decisions.Where(entry => entry.CandidateId == item.Id).OrderByDescending(entry => entry.Sequence).FirstOrDefault();
            if (last is null || !EligibleForSelection(last, includeAfterReportSent: true)
                || item.DataSourceKind is null || item.DataSourceLabel is null
                || !Enum.TryParse<MileageCandidateSource>(item.SourceKind, out var source)
                || !Enum.TryParse<MileageCandidateQualifier>(item.Qualifier, out var qualifier)
                || !Enum.TryParse<MileageCheckOutcome>(last.CheckOutcome, out var check)) continue;
            changed |= await OfferAsync(context, caseId, workId, fields,
                new WorkMileageOffer(source, item.Value, ParseUnit(item.Unit), item.DataSourceKind, item.SourceIdentity,
                    item.DataSourceLabel, item.PolicyKey, item.PolicyVersion, item.ObservedAtUtc, item.Registration,
                    item.ArrivedWithInstruction, RecordedAtUtc: now, Qualifier: qualifier, RawText: item.RawText,
                    Check: check, CheckReason: last.CheckReason, ObservationId: last.ObservationId,
                    CheckVerdict: last.CheckVerdict, FloorMiles: last.FloorMiles, CeilingMiles: last.CeilingMiles,
                    ReadingDateSource: item.ReadingDateSource),
                cancellationToken, item.Id, treatAsUnsent: true);
        }
        return changed;
    }

    private static async Task<DateTimeOffset> ExistingSourceTimeAsync(
        PegasusDbContext context, Guid workId, CaseDataFieldEntity field,
        DateTimeOffset fallback, CancellationToken cancellationToken)
    {
        if (field.SourceKind == CaseDataCodes.VehicleLookup && Guid.TryParse(field.SourceIdentity, out var observationId))
        {
            var retrieved = await context.VehicleLookupObservations.Where(item => item.Id == observationId)
                .Select(item => (DateTimeOffset?)item.RetrievedAtUtc).SingleOrDefaultAsync(cancellationToken);
            if (retrieved is not null)
            {
                return retrieved.Value;
            }
        }
        var snapshot = await context.CaseDataSnapshots.Where(item => item.WorkId == workId)
            .Select(item => new { item.OriginReceivedAtUtc, item.AcceptedAtUtc }).SingleOrDefaultAsync(cancellationToken);
        return snapshot?.OriginReceivedAtUtc ?? snapshot?.AcceptedAtUtc ?? fallback;
    }

    public static async Task WithdrawOldRegistrationAsync(
        PegasusDbContext context,
        CaseDataSnapshotEntity snapshot,
        string? before,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var current = CaseDataFieldWriter.Registration(snapshot);
        static string? Normalize(string? registration) => registration is null ? null
            : string.Concat(registration.Where(char.IsAsciiLetterOrDigit)).ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(before)
            || string.Equals(Normalize(before), Normalize(current), StringComparison.Ordinal))
        {
            return;
        }

        var allCandidates = await context.WorkMileageCandidates
            .Where(item => item.WorkId == snapshot.WorkId).ToListAsync(cancellationToken);
        allCandidates.AddRange(context.WorkMileageCandidates.Local.Where(item => item.WorkId == snapshot.WorkId
            && !allCandidates.Exists(existing => existing.Id == item.Id)));
        // A work with no candidate records predates the ladder: dev leaves its
        // mileage and unit alone when the registration is corrected.
        if (allCandidates.Count == 0) return;
        var candidates = allCandidates.Where(item => item.SourceKind != nameof(MileageCandidateSource.Staff)).ToList();
        var candidateIds = candidates.Select(item => item.Id).ToArray();
        List<WorkMileageDecisionEntity> storedDecisions = candidateIds.Length == 0 ? []
            : await context.WorkMileageDecisions.AsNoTracking()
                .Where(item => candidateIds.Contains(item.CandidateId))
                .OrderByDescending(item => item.Sequence).ToListAsync(cancellationToken);
        var sent = await WorkMileageSentBoundary.HasSentReportAsync(
            context, snapshot.Work.CaseId, snapshot.WorkId, cancellationToken);
        var acceptedAtCorrection = CaseDataFieldValues.AcceptedField(snapshot.Fields, CaseDataFieldNames.VehicleMileage);
        foreach (var candidate in candidates)
        {
            if ((sent && acceptedAtCorrection is not null
                    && candidate.Occurrence.StartsWith("legacy-protected:", StringComparison.Ordinal)
                    && candidate.SourceIdentity == acceptedAtCorrection.SourceIdentity
                    && candidate.Value?.ToString(CultureInfo.InvariantCulture) == acceptedAtCorrection.Value
                    && (candidate.DataSourceKind is null || candidate.DataSourceKind == acceptedAtCorrection.SourceKind))
                || string.IsNullOrWhiteSpace(candidate.Registration)
                || !string.Equals(Normalize(candidate.Registration), Normalize(before), StringComparison.Ordinal))
            {
                continue;
            }
            var last = LatestDecision(candidate.Id);
            if (last?.Decision == "Withdrawn") continue;
            context.WorkMileageDecisions.Add(new()
            {
                Id = Guid.NewGuid(), CandidateId = candidate.Id, Sequence = (last?.Sequence ?? 0) + 1,
                CheckOutcome = last?.CheckOutcome ?? MileageCheckOutcome.NotCheckedYet.ToString(),
                Decision = "Withdrawn", DecisionReason = "DifferentRegistration", DecidedAtUtc = now
            });
        }

        // D15: "every system figure read for the old registration is withdrawn".
        var oldFields = snapshot.Fields.Where(item =>
                item.FieldName is (CaseDataFieldNames.VehicleMileage or CaseDataFieldNames.VehicleMileageUnit)
                && item.SourceKind != CaseDataCodes.StaffCorrection && !IsStaffConfirmed(item))
            .ToArray();
        var staffMileage = snapshot.Fields.FirstOrDefault(item => item.FieldName == CaseDataFieldNames.VehicleMileage
            && IsStaffConfirmed(item));
        var staffUnit = snapshot.Fields.FirstOrDefault(item => item.FieldName == CaseDataFieldNames.VehicleMileageUnit
            && IsStaffConfirmed(item));
        var wasStaffCleared = staffMileage is not null && CaseDataFieldValues.IsCleared(staffMileage);
        if (wasStaffCleared)
        {
            foreach (var candidate in candidates.Where(item => string.IsNullOrWhiteSpace(item.Registration)
                || !string.Equals(Normalize(item.Registration), Normalize(before), StringComparison.Ordinal)))
            {
                var last = LatestDecision(candidate.Id);
                if (last is null || !EligibleForSelection(last, includeAfterReportSent: true)) continue;
                context.WorkMileageDecisions.Add(new()
                {
                    Id = Guid.NewGuid(), CandidateId = candidate.Id, Sequence = last.Sequence + 1,
                    CheckOutcome = last.CheckOutcome, CheckReason = last.CheckReason, CheckVerdict = last.CheckVerdict,
                    FloorMiles = last.FloorMiles, CeilingMiles = last.CeilingMiles, ObservationId = last.ObservationId,
                    Decision = "Replaced", DecisionReason = "StaffCleared", DecidedAtUtc = now
                });
            }
            context.CaseDataFields.Remove(staffMileage!);
            snapshot.Fields.Remove(staffMileage!);
            staffMileage = null;
            if (staffUnit is not null && CaseDataFieldValues.IsCleared(staffUnit))
            {
                context.CaseDataFields.Remove(staffUnit);
                snapshot.Fields.Remove(staffUnit);
                staffUnit = null;
            }
        }
        WorkMileageCandidateEntity? selected = null;
        WorkMileageDecisionEntity? selectedLast = null;
        if (sent && !wasStaffCleared)
        {
            var accepted = CaseDataFieldValues.AcceptedField(snapshot.Fields, CaseDataFieldNames.VehicleMileage);
            WorkMileageCandidateEntity[] matching = accepted is null ? [] : candidates.Where(item =>
                item.SourceIdentity == accepted.SourceIdentity
                && item.Value?.ToString(CultureInfo.InvariantCulture) == accepted.Value
                && (item.DataSourceKind is null || item.DataSourceKind == accepted.SourceKind)).ToArray();
            if (staffMileage is null && matching.Length > 0 && matching.All(item =>
                !item.Occurrence.StartsWith("legacy-protected:", StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(item.Registration)
                && string.Equals(Normalize(item.Registration), Normalize(before), StringComparison.Ordinal)))
            {
                foreach (var field in oldFields)
                {
                    context.CaseDataFields.Remove(field);
                    snapshot.Fields.Remove(field);
                }
                RecordEmpty(context, snapshot.WorkId, MileageDecisionReason.DifferentRegistration, now);
                await EfCaseReportGenerationStore.MarkWorkStaleAsync(context, snapshot.Work.CaseId, snapshot.WorkId,
                    CaseReportStaleReasons.AssessmentFactsChanged, now, cancellationToken);
            }
            return;
        }
        if (!wasStaffCleared && staffMileage is null && !sent)
        {
            // D18: a document naming no registration remains eligible.
            var remaining = candidates.Where(item => string.IsNullOrWhiteSpace(item.Registration)
                || !string.Equals(Normalize(item.Registration), Normalize(before), StringComparison.Ordinal)).ToArray();
            var ids = remaining.Select(item => item.Id).ToArray();
            var decisions = storedDecisions.Where(item => ids.Contains(item.CandidateId)).ToList();
            decisions.AddRange(context.WorkMileageDecisions.Local.Where(item => ids.Contains(item.CandidateId)
                && !decisions.Exists(existing => existing.Id == item.Id)));
            decisions.Sort((left, right) => right.Sequence.CompareTo(left.Sequence));
            var eligible = new List<WorkMileageCandidate>();
            foreach (var item in remaining)
            {
                var last = decisions.Find(decision => decision.CandidateId == item.Id);
                if (last is null || !EligibleForSelection(last)
                    || !Enum.TryParse<MileageCandidateSource>(item.SourceKind, out var source)
                    || !Enum.TryParse<MileageCandidateQualifier>(item.Qualifier, out var qualifier)
                    || !Enum.TryParse<MileageCheckOutcome>(last.CheckOutcome, out var check))
                {
                    continue;
                }
                eligible.Add(new(item.Id, source, item.Value, ParseUnit(item.Unit), item.ObservedAtUtc,
                    item.Registration, qualifier, check, item.ArrivedWithInstruction));
            }
            var decision = WorkMileagePolicy.Decide(new(null, false, false, current, StaffUnit: ParseUnit(staffUnit?.Value)),
                eligible, static (left, right) => MotMileagePackage.Agrees(left, right, null));
            selected = remaining.FirstOrDefault(item => item.Id == decision.Standing?.Id
                && item.DataSourceKind is not null && item.DataSourceLabel is not null);
            if (selected is not null)
            {
                selectedLast = decisions.Find(item => item.CandidateId == selected.Id);
                context.WorkMileageDecisions.Add(new()
                {
                    Id = Guid.NewGuid(), CandidateId = selected.Id, Sequence = (selectedLast?.Sequence ?? 0) + 1,
                    CheckOutcome = selectedLast?.CheckOutcome ?? MileageCheckOutcome.NotCheckedYet.ToString(),
                    Decision = "Standing", DecisionReason = decision.Reason.ToString(), DecidedAtUtc = now
                });
            }
        }
        if (selected is null)
        {
            foreach (var field in oldFields)
            {
                if (staffMileage is not null && !CaseDataFieldValues.IsCleared(staffMileage)
                    && field.FieldName == CaseDataFieldNames.VehicleMileageUnit) continue;
                context.CaseDataFields.Remove(field);
                snapshot.Fields.Remove(field);
            }
            if (staffMileage is null
                && CaseDataFieldValues.AcceptedField(snapshot.Fields, CaseDataFieldNames.VehicleMileage) is null)
            {
                RecordEmpty(context, snapshot.WorkId, MileageDecisionReason.DifferentRegistration, now);
            }
            return;
        }

        var chosen = selected ?? throw new InvalidOperationException("No mileage candidate was selected.");
        ApplySelected(CaseDataFieldNames.VehicleMileage, CaseDataCodes.Integer,
            chosen.Value!.Value.ToString(CultureInfo.InvariantCulture));
        if (staffUnit is null)
        {
            ApplySelected(CaseDataFieldNames.VehicleMileageUnit, CaseDataCodes.Text, chosen.Unit!);
        }

        WorkMileageDecisionEntity? LatestDecision(Guid candidateId)
        {
            var stored = storedDecisions.Find(item => item.CandidateId == candidateId);
            var local = context.WorkMileageDecisions.Local.Where(item => item.CandidateId == candidateId)
                .OrderByDescending(item => item.Sequence).FirstOrDefault();
            return local is not null && (stored is null || local.Sequence > stored.Sequence) ? local : stored;
        }

        void ApplySelected(string name, string type, string value)
        {
            var rows = oldFields.Where(item => item.FieldName == name).ToArray();
            if (rows.Length == 0)
            {
                var added = new CaseDataFieldEntity
                {
                    WorkId = snapshot.WorkId, FieldName = name, ValueKind = CaseDataCodes.Fact,
                    ValueType = type, Value = value, SourceKind = chosen.DataSourceKind!,
                    SourceIdentity = chosen.SourceIdentity, SourceLabel = chosen.DataSourceLabel!,
                    PolicyKey = chosen.PolicyKey, PolicyVersion = chosen.PolicyVersion
                };
                context.CaseDataFields.Add(added);
                if (!snapshot.Fields.Contains(added)) snapshot.Fields.Add(added);
                return;
            }
            foreach (var row in rows)
            {
                row.Value = value;
                row.ValueType = type;
                row.SourceKind = chosen.DataSourceKind!;
                row.SourceIdentity = chosen.SourceIdentity;
                row.SourceLabel = chosen.DataSourceLabel!;
                row.PolicyKey = chosen.PolicyKey;
                row.PolicyVersion = chosen.PolicyVersion;
            }
        }
    }

    public static async Task RecordLookupAbsenceAsync(
        PegasusDbContext context, Guid caseId, Guid workId, List<CaseDataFieldEntity> fields,
        VehicleLookupResult result, MotMileageEstimate? estimate, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var registration = EfVehicleWorkflowStore.CurrentRegistration(
            fields.Where(item => item.FieldName == CaseDataFieldNames.VehicleRegistration)
                .Select(item => (item.ValueKind, item.Value)));
        if (!string.Equals(registration, result.Registration, StringComparison.Ordinal)
            || CaseDataFieldValues.AcceptedField(fields, CaseDataFieldNames.VehicleMileage) is not null
            || fields.Any(item => item.FieldName == CaseDataFieldNames.VehicleMileage
                && item.ValueKind == CaseDataCodes.Confirmed
                && CaseDataFieldValues.IsCleared(item)))
        {
            return;
        }
        if (!WorkMileageHistory.Available(result))
        {
            var (previous, _) = await WorkMileageHistory.FindAsync(context, caseId, registration!, cancellationToken);
            if (previous is not null)
            {
                result = WorkMileageHistory.Read(previous);
                estimate = MotMileagePackage.Estimate(result.MotTests,
                    DateOnly.FromDateTime(result.RetrievedAtUtc.UtcDateTime), result.FirstRegisteredOn);
            }
        }
        var packageReason = estimate is null || !WorkMileageHistory.Available(result) ? null
            : CollisionEngineers.MotMileage.VehicleMileagePolicy.NoFillReason(estimate, MotMileagePackage.WidestRangeMiles);
        var reason = packageReason is not null
            && Enum.TryParse<MileageDecisionReason>(packageReason.ToString(), out var parsed)
                ? parsed : MileageDecisionReason.LookupUnavailable;
        RecordEmpty(context, workId, reason, now);
    }

    private static void RecordEmpty(PegasusDbContext context, Guid workId, MileageDecisionReason reason, DateTimeOffset now) =>
        context.WorkMileageEmptyStates.Add(new() { Id = Guid.NewGuid(), WorkId = workId, Reason = reason.ToString(), RecordedAtUtc = now });

    public static VehicleMileageUnit? ParseUnit(string? value) =>
        CaseOdometer.TryParseUnit(value, out var parsed)
            ? parsed == CaseOdometerUnit.Kilometres ? VehicleMileageUnit.Kilometres : VehicleMileageUnit.Miles
            : null;

    public static MileageCandidateQualifier ReportQualifier(long? value, string? raw, bool notReading)
    {
        if (value == 0) return MileageCandidateQualifier.Zero;
        if (value is null) return MileageCandidateQualifier.Blank;
        if (!notReading) return MileageCandidateQualifier.Reading;
        if (raw?.Contains("extrapolat", StringComparison.OrdinalIgnoreCase) == true) return MileageCandidateQualifier.Extrapolated;
        if (raw?.Contains("research", StringComparison.OrdinalIgnoreCase) == true) return MileageCandidateQualifier.Researched;
        if (raw?.Contains("estimat", StringComparison.OrdinalIgnoreCase) == true) return MileageCandidateQualifier.Estimated;
        return MileageCandidateQualifier.NotReading;
    }

    // Retired evidence is never selected again, including after later plate
    // corrections. Report-sent evidence may be rechecked but not selected.
    internal static bool EligibleForSelection(WorkMileageDecisionEntity decision, bool includeAfterReportSent = false) =>
        decision.Decision != "Withdrawn"
        && (includeAfterReportSent || decision.Decision != "RecordedAfterReportSent")
        && !(decision.Decision == "Replaced"
            && decision.DecisionReason is "ReaderVersionChanged" or "StaffCleared" or "StaffValue");

    internal static bool IsStaffConfirmed(CaseDataFieldEntity field) =>
        field.ValueKind == CaseDataCodes.Confirmed && field.ConfirmedByActor != "system:mileage-ladder";

    private static MileageCandidateSource SourceOf(CaseDataFieldEntity field) => IsStaffConfirmed(field)
        ? MileageCandidateSource.Staff : field.SourceKind switch
    {
        CaseDataCodes.StaffCorrection => MileageCandidateSource.Staff,
        CaseDataCodes.PhotoLink => MileageCandidateSource.PhotoLink,
        CaseDataCodes.VehicleLookup when field.PolicyKey == CollisionEngineers.MotMileage.VehicleMileagePolicy.MethodKey => MileageCandidateSource.ExactMot,
        CaseDataCodes.VehicleLookup => MileageCandidateSource.MotEstimate,
        _ => MileageCandidateSource.Document
    };
}
