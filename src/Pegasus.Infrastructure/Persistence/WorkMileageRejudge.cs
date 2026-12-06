using System.Globalization;
using CollisionEngineers.MotMileage;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.Vehicle;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>Rechecks retained work mileage when a lookup answers.</summary>
internal static class WorkMileageRejudge
{
    internal static async Task AfterRegistrationCorrectionAsync(
        PegasusDbContext context, CaseDataSnapshotEntity snapshot, string? before,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var registration = CaseDataFieldWriter.Registration(snapshot);
        if (string.Equals(before, registration, StringComparison.OrdinalIgnoreCase)) return;
        (VehicleLookupObservationEntity? observation, bool any) = registration is null ? (null, false)
            : await WorkMileageHistory.FindAsync(context, snapshot.Work.CaseId, registration, cancellationToken);
        // A plate with no successful answer has no usable history yet. Rejudge
        // against that absence instead of carrying a verdict from the old car.
        var lookup = observation is null
            ? new VehicleLookupResult(registration ?? string.Empty, VehicleLookupOutcome.Unavailable, "mileage-check", "1",
                "lookup-unavailable", now, null, null, null, [], new VehicleLookupFailure("lookup_unavailable", true))
            : WorkMileageHistory.Read(observation);
        await ApplyAsync(context, snapshot.Work.CaseId, snapshot.WorkId, snapshot.Fields,
            lookup, observation?.Id, now, cancellationToken, notCheckedYet: !any);
    }

    internal static async Task ApplyAsync(
        PegasusDbContext context, Guid caseId, Guid workId, List<CaseDataFieldEntity> fields,
        VehicleLookupResult lookup, Guid? observationId, DateTimeOffset now, CancellationToken cancellationToken, bool notCheckedYet = false)
    {
        var registration = EfVehicleWorkflowStore.CurrentRegistration(fields
            .Where(item => item.FieldName == CaseDataFieldNames.VehicleRegistration)
            .Select(item => (item.ValueKind, item.Value)));
        if (!(notCheckedYet && registration is null)
            && !string.Equals(registration, lookup.Registration, StringComparison.Ordinal)) return;
        var unavailable = !WorkMileageHistory.Available(lookup);
        if (unavailable && !notCheckedYet)
        {
            var (previous, _) = await WorkMileageHistory.FindAsync(context, caseId, registration!, cancellationToken);
            if (previous is not null)
            {
                lookup = WorkMileageHistory.Read(previous);
                observationId = previous.Id;
                unavailable = false;
            }
        }

        var stored = await context.WorkMileageCandidates.Where(item => item.WorkId == workId).ToListAsync(cancellationToken);
        stored.AddRange(context.WorkMileageCandidates.Local.Where(item => item.WorkId == workId
            && !stored.Exists(existing => existing.Id == item.Id)));
        var photoAssets = stored.Where(item => item.SourceKind is nameof(MileageCandidateSource.Dashboard) or nameof(MileageCandidateSource.UnlabelledPhoto))
            .Select(item => Guid.TryParse(item.SourceIdentity, out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty).ToArray();
        var unknownUnitAssets = (await context.DashboardMileageReadings.AsNoTracking()
            .Where(item => photoAssets.Contains(item.IntakeAssetId) && item.Unit == "Unknown")
            .Select(item => item.IntakeAssetId).ToListAsync(cancellationToken)).ToHashSet();
        var ids = stored.Select(item => item.Id).ToArray();
        var history = await context.WorkMileageDecisions.AsNoTracking().Where(item => ids.Contains(item.CandidateId))
            .OrderByDescending(item => item.Sequence).ToListAsync(cancellationToken);
        history.AddRange(context.WorkMileageDecisions.Local.Where(item => ids.Contains(item.CandidateId)
            && !history.Exists(existing => existing.Id == item.Id)));
        history.Sort((left, right) => right.Sequence.CompareTo(left.Sequence));

        var candidates = new List<WorkMileageCandidate>();
        var recordedAfterSent = new List<WorkMileageCandidate>();
        var checks = new Dictionary<Guid, MotMileageRangeCheck>();
        var unavailableChecks = new HashSet<Guid>();
        var pendingChecks = new HashSet<Guid>();
        var ambiguousUnitChecks = new HashSet<Guid>();
        var failedUnknownUnitChecks = new HashSet<Guid>();
        foreach (var item in stored)
        {
            var previous = history.Find(entry => entry.CandidateId == item.Id);
            if (previous is null || !WorkMileageWriter.EligibleForSelection(previous, includeAfterReportSent: true)
                || !Enum.TryParse<MileageCandidateSource>(item.SourceKind, out var source)
                || !Enum.TryParse<MileageCandidateQualifier>(item.Qualifier, out var qualifier)
                || !Enum.TryParse<MileageCheckOutcome>(previous.CheckOutcome, out var outcome)) continue;
            var candidate = new WorkMileageCandidate(item.Id, source, item.Value, WorkMileageWriter.ParseUnit(item.Unit),
                item.ObservedAtUtc, item.Registration, qualifier, outcome, item.ArrivedWithInstruction);
            // An inferred unit belongs to the previous check. Start again from
            // the retained photo's original unit when a lookup changes.
            if (Guid.TryParse(item.SourceIdentity, out var assetId) && unknownUnitAssets.Contains(assetId))
            {
                item.Unit = null;
                candidate = candidate with { Unit = null };
            }
            if (source is (MileageCandidateSource.Dashboard or MileageCandidateSource.UnlabelledPhoto)
                && candidate.Value is > 0 && candidate.Unit is null && (unavailable || notCheckedYet))
            {
                if (notCheckedYet) pendingChecks.Add(item.Id);
                else unavailableChecks.Add(item.Id);
                candidate = candidate with { Check = notCheckedYet ? MileageCheckOutcome.NotCheckedYet : MileageCheckOutcome.CannotCheck };
            }
            if (source is (MileageCandidateSource.Dashboard or MileageCandidateSource.UnlabelledPhoto)
                && candidate.Value is > 0 && candidate.Unit is null && !unavailable && !notCheckedYet
                && (string.IsNullOrWhiteSpace(item.Registration) || string.Equals(
                    string.Concat(item.Registration.Where(char.IsAsciiLetterOrDigit)).ToUpperInvariant(), registration, StringComparison.Ordinal)))
            {
                var miles = MotMileagePackage.Check(lookup.MotTests, candidate with { Unit = VehicleMileageUnit.Miles }, lookup.FirstRegisteredOn);
                var kilometres = MotMileagePackage.Check(lookup.MotTests, candidate with { Unit = VehicleMileageUnit.Kilometres }, lookup.FirstRegisteredOn);
                var milesPass = miles.Outcome == MotMileageRangeOutcome.Passed;
                var kilometresPass = kilometres.Outcome == MotMileageRangeOutcome.Passed;
                var milesFailed = miles.Outcome is MotMileageRangeOutcome.FailedLow or MotMileageRangeOutcome.FailedHigh;
                var kilometresFailed = kilometres.Outcome is MotMileageRangeOutcome.FailedLow or MotMileageRangeOutcome.FailedHigh;
                if ((milesPass && kilometresFailed) || (kilometresPass && milesFailed))
                {
                    var inferred = milesPass ? VehicleMileageUnit.Miles : VehicleMileageUnit.Kilometres;
                    candidate = candidate with { Unit = inferred };
                    item.Unit = inferred.ToString();
                }
                else
                {
                    var bothFailed = milesFailed && kilometresFailed;
                    checks.Add(item.Id, miles);
                    if (!bothFailed) ambiguousUnitChecks.Add(item.Id);
                    else failedUnknownUnitChecks.Add(item.Id);
                    candidate = candidate with { Check = bothFailed ? MileageCheckOutcome.Failed : MileageCheckOutcome.CannotCheck };
                }
            }
            if (source is (MileageCandidateSource.Staff or MileageCandidateSource.Document or MileageCandidateSource.Dashboard or MileageCandidateSource.UnlabelledPhoto or MileageCandidateSource.PhotoLink or MileageCandidateSource.ExactMot)
                && candidate.Value is >= 0 && candidate.Unit is not null && qualifier == MileageCandidateQualifier.Reading
                && (registration is null || source == MileageCandidateSource.Staff || string.IsNullOrWhiteSpace(item.Registration)
                    || string.Equals(string.Concat(item.Registration.Where(char.IsAsciiLetterOrDigit)).ToUpperInvariant(),
                        registration, StringComparison.Ordinal)))
            {
                if (notCheckedYet)
                {
                    pendingChecks.Add(item.Id);
                    candidate = candidate with { Check = MileageCheckOutcome.NotCheckedYet };
                }
                else if (unavailable)
                {
                    unavailableChecks.Add(item.Id);
                    candidate = candidate with { Check = MileageCheckOutcome.CannotCheck };
                }
                else
                {
                    var check = MotMileagePackage.Check(lookup.MotTests, candidate, lookup.FirstRegisteredOn);
                    checks.Add(item.Id, check);
                    candidate = candidate with { Check = check.Outcome switch
                    {
                        MotMileageRangeOutcome.Passed => MileageCheckOutcome.Passed,
                        MotMileageRangeOutcome.FailedLow or MotMileageRangeOutcome.FailedHigh => MileageCheckOutcome.Failed,
                        _ => MileageCheckOutcome.CannotCheck
                    } };
                }
            }
            if (previous.Decision == "RecordedAfterReportSent") recordedAfterSent.Add(candidate);
            else candidates.Add(candidate);
        }

        var current = CaseDataFieldValues.AcceptedField(fields, CaseDataFieldNames.VehicleMileage);
        var currentUnit = CaseDataFieldValues.Accepted(fields, CaseDataFieldNames.VehicleMileageUnit);
        var retained = current is null ? null : stored.FindLast(item => item.SourceIdentity == current.SourceIdentity
            && item.Value?.ToString(CultureInfo.InvariantCulture) == current.Value);
        var standing = retained is null ? null : candidates.Find(item => item.Id == retained.Id);
        // A pre-ladder value has no ledger row to rejudge. Leave it in place
        // until an arriving candidate creates its ledger through OfferAsync.
        if (current is not null && stored.Count == 0) return;
        if (current is not null && WorkMileageWriter.IsStaffConfirmed(current)
            && standing?.Source != MileageCandidateSource.Staff
            && long.TryParse(current.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var staffValue))
        {
            standing = new(Guid.Empty, MileageCandidateSource.Staff, staffValue, WorkMileageWriter.ParseUnit(currentUnit),
                now, registration, MileageCandidateQualifier.Reading, MileageCheckOutcome.NotCheckedYet);
        }
        // An unchecked photo cannot remain standing by virtue of its old check.
        if (standing is { Source: MileageCandidateSource.Dashboard or MileageCandidateSource.UnlabelledPhoto,
            Check: MileageCheckOutcome.NotCheckedYet or MileageCheckOutcome.CannotCheck }) standing = null;
        var cleared = fields.Any(item => item.FieldName == CaseDataFieldNames.VehicleMileage
            && WorkMileageWriter.IsStaffConfirmed(item) && CaseDataFieldValues.IsCleared(item));
        var sent = await WorkMileageSentBoundary.HasSentReportAsync(context, caseId, workId, cancellationToken);
        var staffUnit = fields.Find(item => item.FieldName == CaseDataFieldNames.VehicleMileageUnit
            && WorkMileageWriter.IsStaffConfirmed(item));
        var estimate = MotMileagePackage.Estimate(lookup.MotTests, DateOnly.FromDateTime(lookup.RetrievedAtUtc.UtcDateTime), lookup.FirstRegisteredOn);
        var rate = MotMileagePlausibilityPolicy.OwnMilesPerDay(estimate);
        var protectedStanding = retained is not null && retained.Occurrence.StartsWith("legacy-protected:", StringComparison.Ordinal)
            && standing?.Id == retained.Id;
        var decision = WorkMileagePolicy.Decide(new(standing, cleared, sent, registration,
            StaffUnit: WorkMileageWriter.ParseUnit(staffUnit?.Value), ProtectStandingFromCheck: protectedStanding),
            candidates, (left, right) => MotMileagePackage.Agrees(left, right, rate));

        foreach (var candidate in candidates.Concat(recordedAfterSent))
        {
            var previous = history.Find(item => item.CandidateId == candidate.Id)!;
            checks.TryGetValue(candidate.Id, out var check);
            var status = previous.Decision == "RecordedAfterReportSent" ? previous.Decision
                : decision.Standing?.Id == candidate.Id ? "Standing" : "Held";
            var missingHistory = unavailableChecks.Contains(candidate.Id);
            var pending = pendingChecks.Contains(candidate.Id);
            var checkObservation = missingHistory || pending ? null : check is null ? previous.ObservationId : observationId;
            var ambiguousUnit = ambiguousUnitChecks.Contains(candidate.Id);
            var failedUnknownUnit = failedUnknownUnitChecks.Contains(candidate.Id);
            var verdict = pending ? null : missingHistory || ambiguousUnit ? MotMileageRangeOutcome.CannotCheck.ToString()
                : failedUnknownUnit ? "Failed" : check?.Outcome.ToString() ?? previous.CheckVerdict;
            var reason = pending ? null : missingHistory ? MileageDecisionReason.LookupUnavailable.ToString()
                : ambiguousUnit || failedUnknownUnit ? Pegasus.Core.ImageIntake.DashboardDeclineReason.AmbiguousUnit.ToString() : check?.Reason.ToString() ?? previous.CheckReason;
            var floor = missingHistory || pending ? null : check?.FloorMiles ?? (check is null ? previous.FloorMiles : null);
            var ceiling = missingHistory || pending ? null : check?.CeilingMiles ?? (check is null ? previous.CeilingMiles : null);
            if (previous.Decision == status && previous.DecisionReason == decision.Reason.ToString()
                && previous.CheckOutcome == candidate.Check.ToString()
                && previous.ObservationId == checkObservation && previous.CheckVerdict == verdict
                && previous.CheckReason == reason && previous.FloorMiles == floor && previous.CeilingMiles == ceiling) continue;
            context.WorkMileageDecisions.Add(new()
            {
                Id = Guid.NewGuid(), CandidateId = candidate.Id, Sequence = previous.Sequence + 1,
                CheckOutcome = candidate.Check.ToString(), CheckVerdict = verdict, CheckReason = reason,
                FloorMiles = floor, CeilingMiles = ceiling, ObservationId = checkObservation,
                Decision = status, DecisionReason = decision.Reason.ToString(), DecidedAtUtc = now
            });
        }

        if (sent || cleared || standing?.Source == MileageCandidateSource.Staff
            || (decision.Standing is not null && decision.Standing.Id == standing?.Id)) return;
        if (decision.Standing is null)
        {
            if (current is null) return;
            Clear(CaseDataFieldNames.VehicleMileage, CaseDataCodes.Integer);
            if (staffUnit is null) Clear(CaseDataFieldNames.VehicleMileageUnit, CaseDataCodes.Text);
            context.WorkMileageEmptyStates.Add(new() { Id = Guid.NewGuid(), WorkId = workId,
                Reason = decision.Reason.ToString(), RecordedAtUtc = now });
            return;
        }
        var selected = stored.Find(item => item.Id == decision.Standing.Id);
        if (selected?.DataSourceKind is null || selected.DataSourceLabel is null) return;
        Set(CaseDataFieldNames.VehicleMileage, CaseDataCodes.Integer, selected.Value!.Value.ToString(CultureInfo.InvariantCulture), selected);
        if (staffUnit is null) Set(CaseDataFieldNames.VehicleMileageUnit, CaseDataCodes.Text, selected.Unit!, selected);

        void Clear(string name, string type)
        {
            var row = fields.Find(item => item.FieldName == name && item.ValueKind == CaseDataCodes.Confirmed);
            if (row is null)
            {
                row = new CaseDataFieldEntity { WorkId = workId, FieldName = name, ValueKind = CaseDataCodes.Confirmed,
                    ValueType = type, Value = string.Empty, SourceKind = CaseDataCodes.VehicleLookup,
                    SourceIdentity = observationId?.ToString("D") ?? current!.SourceIdentity,
                    SourceLabel = observationId is null ? current!.SourceLabel : lookup.Provider,
                    PolicyKey = "mileage-check", PolicyVersion = 1 };
                context.CaseDataFields.Add(row);
                if (!fields.Contains(row)) fields.Add(row);
            }
            row.Value = string.Empty;
            row.SourceKind = observationId is null ? current!.SourceKind : CaseDataCodes.VehicleLookup;
            row.SourceIdentity = observationId?.ToString("D") ?? current!.SourceIdentity;
            row.SourceLabel = observationId is null ? current!.SourceLabel : lookup.Provider;
            row.ConfirmedByActor = "system:mileage-ladder";
            row.ConfirmedAtUtc = now;
        }

        void Set(string name, string type, string value, WorkMileageCandidateEntity selected)
        {
            var row = fields.Find(item => item.FieldName == name && item.ValueKind == CaseDataCodes.Confirmed)
                ?? fields.Find(item => item.FieldName == name && item.ValueKind == CaseDataCodes.Fact);
            if (row is null)
            {
                var deleted = context.ChangeTracker.Entries<CaseDataFieldEntity>().FirstOrDefault(entry =>
                    entry.State == EntityState.Deleted && entry.Entity.WorkId == workId
                    && entry.Entity.FieldName == name && entry.Entity.ValueKind == CaseDataCodes.Fact);
                if (deleted is not null)
                {
                    row = deleted.Entity;
                    deleted.State = EntityState.Modified;
                    if (!fields.Contains(row)) fields.Add(row);
                }
            }
            if (row is null)
            {
                row = new CaseDataFieldEntity { WorkId = workId, FieldName = name, ValueKind = CaseDataCodes.Fact,
                    ValueType = type, Value = value, SourceKind = selected.DataSourceKind!,
                    SourceIdentity = selected.SourceIdentity, SourceLabel = selected.DataSourceLabel!,
                    PolicyKey = selected.PolicyKey, PolicyVersion = selected.PolicyVersion };
                context.CaseDataFields.Add(row);
                if (!fields.Contains(row)) fields.Add(row);
            }
            row.Value = value;
            row.SourceKind = selected.DataSourceKind!;
            row.SourceIdentity = selected.SourceIdentity;
            row.SourceLabel = selected.DataSourceLabel!;
            row.PolicyKey = selected.PolicyKey;
            row.PolicyVersion = selected.PolicyVersion;
        }
    }
}
