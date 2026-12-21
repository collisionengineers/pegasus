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
    private const int ReaderVersionHashLength = 16;

    // WorkMileageCandidates.Occurrence is nvarchar(100) in a composite unique
    // index; hashing ReaderVersion keeps the key bounded as library version
    // strings grow while still distinguishing every reader change.
    internal static string OccurrenceFor(WorkMileageOffer offer)
    {
        if (offer.Source == MileageCandidateSource.PhotoLink)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{offer.PolicyKey}:{offer.Value}:{offer.Unit}");
        }
        if (offer.ReaderVersion is null)
        {
            return offer.PolicyKey;
        }
        var suffix = $":rv-{CaseOperationReplay.Hash(offer.ReaderVersion)[..ReaderVersionHashLength]}";
        return offer.PolicyKey.Length + suffix.Length <= WorkMileageModelConfiguration.OccurrenceMaxLength
            ? $"{offer.PolicyKey}{suffix}"
            : $"rv-{CaseOperationReplay.Hash($"{offer.PolicyKey}\0{offer.ReaderVersion}")[..32]}";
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
        var occurrence = OccurrenceFor(offer);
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
            offer.Registration, offer.Value == 0 && offer.Source is MileageCandidateSource.Document or MileageCandidateSource.OwnEstimate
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
            ownMilesPerDay = MotMileagePackage.OwnMilesPerDay(estimate);
        }
        if (MotMileagePackage.IsCheckable(candidate, registration, offered: true))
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
                var check = MotMileagePackage.CheckOutcome(result.Outcome);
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
        var savedCandidates = await WorkMileageLedger.LoadCandidatesAsync(context, workId, ordered: true, cancellationToken);
        // Preserve an unmatched current row when another source arrives. Only a
        // work with no candidate records is a pre-ladder work under D14.
        if (field is not null && standing is not null
            && !savedCandidates.Any(item => WorkMileageLedger.MatchesAccepted(field, standing.Unit, item)))
        {
            var local = context.WorkMileageCandidates.Local.FirstOrDefault(item => item.WorkId == workId
                && WorkMileageLedger.MatchesAccepted(field, standing.Unit, item));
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
                        or MileageCandidateSource.OwnEstimate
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
        var ledger = await WorkMileageLedger.LoadAsync(context, workId, savedCandidates, cancellationToken);
        var outcomes = ledger.Decisions;
        outcomes.Sort((left, right) => right.Sequence.CompareTo(left.Sequence));
        var all = new List<WorkMileageCandidate>();
        foreach (var saved in savedCandidates)
        {
            var latest = outcomes.Find(item => item.CandidateId == saved.Id);
            if (latest is null || !EligibleForSelection(latest)) continue;
            var rebuilt = WorkMileageLedger.Rebuild(saved, latest);
            if (rebuilt is not null) all.Add(rebuilt);
        }
        if (field is not null && standing is not null)
        {
            var retained = ledger.FindStanding(field, standing.Unit);
            if (retained is not null) standing = all.Find(item => item.Id == retained.Id);
        }
        var staffUnitField = fields.SingleOrDefault(item => item.FieldName == CaseDataFieldNames.VehicleMileageUnit
            && IsStaffConfirmed(item));
        var staffUnit = ParseUnit(staffUnitField?.Value);
        var superseded = offer.ReaderVersion is null || sent || (staffUnit is not null && !WorkMileagePolicy.SameUnit(candidate.Unit, staffUnit, unitlessIsMiles: true))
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
                ledger.StageDecision(new()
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
        // Our own estimate is recorded, and never changes a mileage the work
        // has: neither replaces nor clears it.
        var keepsMileage = !sent && !WorkMileagePolicy.MayDecideOnArrival(candidate.Source, hadStanding);
        if (keepsMileage)
        {
            decision = new(standing, MileageDecisionReason.LowerRank);
        }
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
        if (reconsiderCandidateId is null) ledger.StageCandidate(new()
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
        ledger.StageDecision(new()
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
            ledger.StageDecision(new()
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
                ledger.StageDecision(new()
                {
                    Id = Guid.NewGuid(), CandidateId = chosen.Id, Sequence = (last?.Sequence ?? 0) + 1,
                    CheckOutcome = chosen.Check.ToString(), Decision = "Standing",
                    DecisionReason = decision.Reason.ToString(), DecidedAtUtc = offer.RecordedAtUtc ?? offer.ObservedAtUtc
                });
                offer = offer with
                {
                    Value = chosen.Value, Unit = chosen.Unit,
                    SourceKind = retained.DataSourceKind, SourceIdentity = retained.SourceIdentity,
                    SourceLabel = retained.DataSourceLabel, PolicyKey = retained.PolicyKey, PolicyVersion = retained.PolicyVersion
                };
                selected = true;
            }
        }
        if (!selected)
        {
            if (keepsMileage)
            {
                return false;
            }
            if (decision.Standing is null)
            {
                ledger.RecordEmpty(decision.Reason, offer.RecordedAtUtc ?? offer.ObservedAtUtc);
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
            ledger.StageDecision(new()
            {
                Id = Guid.NewGuid(), CandidateId = previousId,
                Sequence = (outcomes.Find(item => item.CandidateId == previousId)?.Sequence ?? 0) + 1,
                CheckOutcome = standing.Check.ToString(),
                Decision = "Replaced", DecisionReason = MileageDecisionReason.LowerRank.ToString(),
                DecidedAtUtc = offer.RecordedAtUtc ?? offer.ObservedAtUtc
            });
        }

        Set(CaseDataFieldNames.VehicleMileage, CaseDataCodes.Integer, offer.Value!.Value.ToString(CultureInfo.InvariantCulture));
        Set(CaseDataFieldNames.VehicleMileageUnit, CaseDataCodes.Text, FormatUnit(offer.Unit!.Value));
        return true;

        void ClearSystem(string name, string type)
        {
            var confirmed = fields.SingleOrDefault(item => item.FieldName == name && item.ValueKind == CaseDataCodes.Confirmed);
            if (confirmed is not null && IsStaffConfirmed(confirmed))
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

    internal static string FormatUnit(VehicleMileageUnit unit) => unit switch
    {
        VehicleMileageUnit.Miles => CaseOdometer.Format(CaseOdometerUnit.Miles),
        VehicleMileageUnit.Kilometres => CaseOdometer.Format(CaseOdometerUnit.Kilometres),
        _ => throw new ArgumentOutOfRangeException(nameof(unit), "The mileage unit is invalid.")
    };

    internal static async Task<bool> ReconsiderAsync(
        PegasusDbContext context, Guid caseId, Guid workId, List<CaseDataFieldEntity> fields,
        IReadOnlyCollection<Guid> candidateIds, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (candidateIds.Count == 0) return false;
        var ledger = await WorkMileageLedger.LoadForIdsAsync(context, workId, candidateIds, cancellationToken);
        var candidates = ledger.Candidates;
        var decisions = ledger.Decisions;
        var changed = false;
        foreach (var item in candidates.OrderBy(item => item.ObservedAtUtc))
        {
            var last = decisions.Where(entry => entry.CandidateId == item.Id).OrderByDescending(entry => entry.Sequence).FirstOrDefault();
            if (item.PickOnly || last is null || !EligibleForSelection(last, includeAfterReportSent: true)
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
        if (string.IsNullOrWhiteSpace(before)
            || string.Equals(WorkMileagePolicy.NormalizeRegistration(before), WorkMileagePolicy.NormalizeRegistration(current), StringComparison.Ordinal))
        {
            return;
        }

        var allCandidates = await WorkMileageLedger.LoadCandidatesAsync(context, snapshot.WorkId,
            ordered: false, cancellationToken, tracked: true);
        // A work with no candidate records predates the ladder: dev leaves its
        // mileage and unit alone when the registration is corrected.
        if (allCandidates.Count == 0) return;
        var candidates = allCandidates.Where(item => item.SourceKind != nameof(MileageCandidateSource.Staff)).ToList();
        var candidateIds = candidates.Select(item => item.Id).ToArray();
        var ledger = await WorkMileageLedger.LoadStoredDecisionsAsync(context, snapshot.WorkId,
            allCandidates, candidateIds, cancellationToken);
        var storedDecisions = ledger.Decisions;
        var sent = await WorkMileageSentBoundary.HasSentReportAsync(
            context, snapshot.Work.CaseId, snapshot.WorkId, cancellationToken);
        var acceptedAtCorrection = CaseDataFieldValues.AcceptedField(snapshot.Fields, CaseDataFieldNames.VehicleMileage);
        var unitAtCorrection = CaseDataFieldValues.Accepted(snapshot.Fields, CaseDataFieldNames.VehicleMileageUnit);
        var acceptedUnitAtCorrection = string.IsNullOrWhiteSpace(unitAtCorrection) ? VehicleMileageUnit.Miles : ParseUnit(unitAtCorrection);
        // Resolve a pick before this correction withdraws old-plate candidates.
        var pickLedger = await WorkMileageLedger.LoadAsync(context, snapshot.WorkId, allCandidates, cancellationToken);
        var standingAtCorrection = pickLedger.FindStanding(acceptedAtCorrection, acceptedUnitAtCorrection);
        var pickedAtCorrection = standingAtCorrection?.PickedCandidateId is { } pickedId
            ? pickLedger.ResolvePickedSource(pickedId) : null;
        foreach (var candidate in candidates)
        {
            if ((sent && acceptedAtCorrection is not null
                    && candidate.Occurrence.StartsWith("legacy-protected:", StringComparison.Ordinal)
                    && WorkMileageLedger.MatchesAccepted(acceptedAtCorrection, acceptedUnitAtCorrection, candidate))
                || string.IsNullOrWhiteSpace(candidate.Registration)
                || !string.Equals(WorkMileagePolicy.NormalizeRegistration(candidate.Registration), WorkMileagePolicy.NormalizeRegistration(before), StringComparison.Ordinal))
            {
                continue;
            }
            var last = ledger.LatestStoredOrLocal(candidate.Id);
            if (last?.Decision == "Withdrawn") continue;
            ledger.StageDecision(new()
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
        // A staff pick inherits the selected source's registration on correction.
        // The staff row must not protect a pick for the old car.
        if (staffMileage is not null && !CaseDataFieldValues.IsCleared(staffMileage))
        {
            var staffPick = standingAtCorrection;
            var picked = pickedAtCorrection;
            if (picked is not null && !string.IsNullOrWhiteSpace(picked.Registration)
                && string.Equals(WorkMileagePolicy.NormalizeRegistration(picked.Registration),
                    WorkMileagePolicy.NormalizeRegistration(before), StringComparison.Ordinal))
            {
                var last = pickLedger.Latest(staffPick!.Id)!;
                pickLedger.StageDecision(new()
                {
                    Id = Guid.NewGuid(), CandidateId = staffPick!.Id, Sequence = last.Sequence + 1,
                    CheckOutcome = last.CheckOutcome, Decision = "Withdrawn",
                    DecisionReason = MileageDecisionReason.DifferentRegistration.ToString(), DecidedAtUtc = now
                });
                var mileageFields = snapshot.Fields.Where(item => item.FieldName is
                    CaseDataFieldNames.VehicleMileage or CaseDataFieldNames.VehicleMileageUnit).ToArray();
                foreach (var field in mileageFields)
                {
                    context.CaseDataFields.Remove(field);
                    snapshot.Fields.Remove(field);
                }
                pickLedger.RecordEmpty(MileageDecisionReason.DifferentRegistration, now);
                if (sent)
                    await EfCaseReportGenerationStore.MarkWorkStaleAsync(context, snapshot.Work.CaseId, snapshot.WorkId,
                        CaseReportStaleReasons.AssessmentFactsChanged, now, cancellationToken);
                return;
            }
        }
        var wasStaffCleared = staffMileage is not null && CaseDataFieldValues.IsCleared(staffMileage);
        if (wasStaffCleared)
        {
            foreach (var candidate in candidates.Where(item => string.IsNullOrWhiteSpace(item.Registration)
                || !string.Equals(WorkMileagePolicy.NormalizeRegistration(item.Registration), WorkMileagePolicy.NormalizeRegistration(before), StringComparison.Ordinal)))
            {
                var last = ledger.LatestStoredOrLocal(candidate.Id);
                if (last is null || !EligibleForSelection(last, includeAfterReportSent: true)) continue;
                ledger.StageDecision(new()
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
                WorkMileageLedger.MatchesAccepted(accepted, acceptedUnitAtCorrection, item)).ToArray();
            if (staffMileage is null && matching.Length > 0 && matching.All(item =>
                !item.Occurrence.StartsWith("legacy-protected:", StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(item.Registration)
                && string.Equals(WorkMileagePolicy.NormalizeRegistration(item.Registration), WorkMileagePolicy.NormalizeRegistration(before), StringComparison.Ordinal)))
            {
                foreach (var field in oldFields)
                {
                    context.CaseDataFields.Remove(field);
                    snapshot.Fields.Remove(field);
                }
                ledger.RecordEmpty(MileageDecisionReason.DifferentRegistration, now);
                await EfCaseReportGenerationStore.MarkWorkStaleAsync(context, snapshot.Work.CaseId, snapshot.WorkId,
                    CaseReportStaleReasons.AssessmentFactsChanged, now, cancellationToken);
            }
            return;
        }
        if (!wasStaffCleared && staffMileage is null && !sent)
        {
            // D18: a document naming no registration remains eligible.
            var remaining = candidates.Where(item => string.IsNullOrWhiteSpace(item.Registration)
                || !string.Equals(WorkMileagePolicy.NormalizeRegistration(item.Registration), WorkMileagePolicy.NormalizeRegistration(before), StringComparison.Ordinal)).ToArray();
            var ids = remaining.Select(item => item.Id).ToArray();
            var decisions = storedDecisions.Where(item => ids.Contains(item.CandidateId)).ToList();
            decisions.AddRange(context.WorkMileageDecisions.Local.Where(item => ids.Contains(item.CandidateId)
                && !decisions.Exists(existing => existing.Id == item.Id)));
            decisions.Sort((left, right) => right.Sequence.CompareTo(left.Sequence));
            var eligible = new List<WorkMileageCandidate>();
            foreach (var item in remaining)
            {
                var last = decisions.Find(decision => decision.CandidateId == item.Id);
                if (last is null || !EligibleForSelection(last)) continue;
                var rebuilt = WorkMileageLedger.Rebuild(item, last);
                if (rebuilt is not null) eligible.Add(rebuilt);
            }
            var decision = WorkMileagePolicy.Decide(new(null, false, false, current, StaffUnit: ParseUnit(staffUnit?.Value)),
                eligible, static (left, right) => MotMileagePackage.Agrees(left, right, null));
            selected = remaining.FirstOrDefault(item => item.Id == decision.Standing?.Id
                && item.DataSourceKind is not null && item.DataSourceLabel is not null);
            if (selected is not null)
            {
                selectedLast = decisions.Find(item => item.CandidateId == selected.Id);
                ledger.StageDecision(new()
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
                ledger.RecordEmpty(MileageDecisionReason.DifferentRegistration, now);
            }
            return;
        }

        var chosen = selected ?? throw new InvalidOperationException("No mileage candidate was selected.");
        ApplySelected(CaseDataFieldNames.VehicleMileage, CaseDataCodes.Integer,
            chosen.Value!.Value.ToString(CultureInfo.InvariantCulture));
        if (staffUnit is null)
        {
            ApplySelected(CaseDataFieldNames.VehicleMileageUnit, CaseDataCodes.Text,
                FormatUnit(Enum.Parse<VehicleMileageUnit>(chosen.Unit!, ignoreCase: false)));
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
            : MotMileagePackage.NoFillReason(estimate);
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

    // Retired evidence is never selected again, including after later plate
    // corrections. Report-sent evidence may be rechecked but not selected.
    internal static bool EligibleForSelection(WorkMileageDecisionEntity decision, bool includeAfterReportSent = false) =>
        decision.Decision != "Withdrawn"
        && (includeAfterReportSent || decision.Decision != "RecordedAfterReportSent")
        && !(decision.Decision == "Replaced"
            && decision.DecisionReason is "ReaderVersionChanged" or "StaffCleared" or "StaffValue");

    internal static bool IsStaffConfirmed(CaseDataFieldEntity field) =>
        field.ValueKind == CaseDataCodes.Confirmed && field.ConfirmedByActor != "system:mileage-ladder";

    internal static MileageCandidateSource SourceOf(CaseDataFieldEntity field) => IsStaffConfirmed(field)
        ? MileageCandidateSource.Staff : field.SourceKind switch
    {
        CaseDataCodes.StaffCorrection => MileageCandidateSource.Staff,
        CaseDataCodes.PhotoLink => MileageCandidateSource.PhotoLink,
        CaseDataCodes.VehicleLookup when MotMileagePackage.IsExactReading(field.PolicyKey) => MileageCandidateSource.ExactMot,
        CaseDataCodes.VehicleLookup => MileageCandidateSource.MotEstimate,
        _ when field.PolicyKey == CaseVehicleMileageSourcePolicy.OwnEstimatePolicyKey => MileageCandidateSource.OwnEstimate,
        _ => MileageCandidateSource.Document
    };
}
