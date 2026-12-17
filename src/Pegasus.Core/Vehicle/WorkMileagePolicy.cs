namespace Pegasus.Core.Vehicle;

/// <summary>Decides the working mileage from retained candidates.</summary>
public static class WorkMileagePolicy
{
    public static WorkMileageDecision Decide(
        WorkMileageState state,
        IReadOnlyList<WorkMileageCandidate> candidates,
        Func<WorkMileageCandidate, WorkMileageCandidate, bool> agrees)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(agrees);

        // A reading retained only for selection cannot stand or affect a decision.
        if (state.Standing?.PickOnly == true) state = state with { Standing = null };

        // D15: "If staff deliberately empty the Mileage box, the system does not refill it".
        if (state.StaffCleared && !state.StaffAction)
        {
            return new(null, MileageDecisionReason.StaffCleared);
        }

        // D1: "after that the box shows the newer figure as a notice only".
        if (state.ReportSent && !state.StaffAction)
        {
            return new(state.Standing, MileageDecisionReason.ReportSent);
        }

        // D1: "Staff-typed (never replaced by the system)".
        if (!state.StaffAction && state.Standing is { Source: MileageCandidateSource.Staff })
        {
            return new(state.Standing, MileageDecisionReason.StaffValue);
        }

        // The lead's provisional rule: labelled dashboards take precedence over
        // unlabelled photos, and same-kind readings must agree with each other.
        // Every source remains a separate retained candidate for provenance.
        // D47: a reading stored only to be picked never fills, corroborates or conflicts.
        var allCandidates = candidates.Where(item => !item.PickOnly).ToList();
        if (state.Standing is { } prior && IsPhoto(prior.Source) && allCandidates.All(item => item.Id != prior.Id))
            allCandidates.Add(prior);
        var photos = allCandidates.Where(item => IsPhoto(item.Source) && item.Value is > 0
            && item.Qualifier == MileageCandidateQualifier.Reading && IsForWork(item, state.Registration)
            && (item.Source != MileageCandidateSource.UnlabelledPhoto
                || (item.Check == MileageCheckOutcome.Passed && item.Unit is not null))).ToArray();
        var preferred = photos.Any(item => item.Source == MileageCandidateSource.Dashboard)
            ? photos.Where(item => item.Source == MileageCandidateSource.Dashboard).ToArray() : photos;
        var photoConflict = preferred.SelectMany((first, index) => preferred.Skip(index + 1)
            .Select(second => (first, second))).Any(pair => !agrees(pair.first, pair.second));
        var eligiblePhotos = photoConflict ? new HashSet<Guid>() : preferred.Select(item => item.Id).ToHashSet();
        var effectiveCandidates = allCandidates.Where(item => !IsPhoto(item.Source) || eligiblePhotos.Contains(item.Id)).ToArray();

        var standing = state.ProtectStandingFromCheck && state.Standing is not null
            ? state.Standing with { Check = MileageCheckOutcome.NotCheckedYet } : state.Standing;
        if (standing is not null && IsPhoto(standing.Source) && !eligiblePhotos.Contains(standing.Id)) standing = null;
        if (standing is not null && IsPhoto(standing.Source)
            && (standing.Check != MileageCheckOutcome.Passed || string.IsNullOrWhiteSpace(state.Registration))) standing = null;
        var reason = photoConflict ? MileageDecisionReason.ConflictingReadings : MileageDecisionReason.NoCandidate;
        if (standing is not null && standing.Source != MileageCandidateSource.Staff
            && !IsForWork(standing, state.Registration))
        {
            standing = null;
        }
        foreach (var original in effectiveCandidates.OrderBy(item => GetRank(item.Source)))
        {
            var candidate = state.ProtectStandingFromCheck && original.Id == state.Standing?.Id
                ? original with { Check = MileageCheckOutcome.NotCheckedYet } : original;
            // D15: "every system figure read for the old registration is withdrawn".
            if (candidate.Source != MileageCandidateSource.Staff
                && !IsForWork(candidate, state.Registration))
            {
                if (standing is null) reason = MileageDecisionReason.DifferentRegistration;
                continue;
            }

            if (IsPhoto(candidate.Source) && string.IsNullOrWhiteSpace(state.Registration))
            {
                if (standing is null) reason = MileageDecisionReason.UncheckedDashboard;
                continue;
            }

            // D11: "A figure marked estimated, extrapolated or researched never fills".
            if (IsFiledDocument(candidate.Source)
                && candidate.Qualifier != MileageCandidateQualifier.Reading)
            {
                if (standing is null) reason = MileageDecisionReason.NotAReading;
                continue;
            }

            if (candidate.Value is null || (candidate.Unit is null
                && !(IsPhoto(candidate.Source) && candidate.Check == MileageCheckOutcome.Failed)))
            {
                if (standing is null) reason = MileageDecisionReason.NotAReading;
                continue;
            }
            if (!state.StaffAction && state.StaffUnit is { } staffUnit && !SameUnit(candidate.Unit, staffUnit))
            {
                if (standing is null) reason = MileageDecisionReason.StaffUnit;
                continue;
            }

            // D2: "Leave empty, show both. Nothing fills."
            if (candidate.Check == MileageCheckOutcome.Failed
                && candidate.Source is (MileageCandidateSource.Document or MileageCandidateSource.ExactMot or MileageCandidateSource.Dashboard or MileageCandidateSource.UnlabelledPhoto or MileageCandidateSource.PhotoLink or MileageCandidateSource.OwnEstimate)
                && (standing is null || GetRank(candidate.Source) <= GetRank(standing.Source)))
            {
                // D2: "If a dashboard reading agrees with one of them, that one fills automatically".
                var dashboards = effectiveCandidates.Where(other =>
                    IsPhoto(other.Source)
                    && other.Qualifier == MileageCandidateQualifier.Reading
                    && other.Check == MileageCheckOutcome.Passed
                    && IsForWork(other, state.Registration)).ToArray();
                var matchingReading = Array.Find(dashboards, dashboard => agrees(dashboard, candidate));
                if (matchingReading is not null)
                {
                    return CheckResolution(IsPhoto(candidate.Source) ? matchingReading : candidate);
                }
                var estimateSide = standing is { Source: MileageCandidateSource.MotEstimate or MileageCandidateSource.ExactMot }
                    ? standing
                    : effectiveCandidates.Where(other => other.Source is (MileageCandidateSource.MotEstimate or MileageCandidateSource.ExactMot)
                        && other.Check != MileageCheckOutcome.Failed && other.Value is not null && other.Unit is not null
                        && IsForWork(other, state.Registration))
                        .OrderByDescending(other => other.ObservedAt).FirstOrDefault();
                var matchingEstimate = estimateSide is null
                    ? null : Array.Find(dashboards, dashboard => agrees(dashboard, estimateSide));
                if (matchingEstimate is not null)
                {
                    // D1: the corroborating dashboard is above the MOT estimate.
                    return CheckResolution(matchingEstimate);
                }
                return new(state.ProtectStandingFromCheck ? state.Standing : null, MileageDecisionReason.ConflictingReadings);
            }

            // D10: "A machine-read dashboard figure does not fill on its own when nothing can check it".
            if (IsPhoto(candidate.Source)
                && candidate.Check is (MileageCheckOutcome.NotCheckedYet or MileageCheckOutcome.CannotCheck))
            {
                if (standing is null) reason = MileageDecisionReason.UncheckedDashboard;
                continue;
            }

            if (standing is null || GetRank(candidate.Source) < GetRank(standing.Source)
                || (state.StaffAction && candidate.Source == MileageCandidateSource.Staff))
            {
                standing = candidate;
                reason = MileageDecisionReason.Selected;
                continue;
            }

            // Our own estimate never replaces the mileage (operator, 17 December
            // 2026): of two of our own estimates, the one filed first stands,
            // as it would have when the later one arrived.
            if (!state.ProtectStandingFromCheck && candidate.Source == MileageCandidateSource.OwnEstimate
                && standing.Source == MileageCandidateSource.OwnEstimate
                && candidate.ObservedAt < standing.ObservedAt)
            {
                standing = candidate;
                reason = MileageDecisionReason.Selected;
                continue;
            }

            // The newest re-lookup estimate supersedes an older estimate.
            if (!state.ProtectStandingFromCheck && candidate.Source == MileageCandidateSource.MotEstimate
                && standing.Source == MileageCandidateSource.MotEstimate
                && candidate.ObservedAt > standing.ObservedAt)
            {
                standing = candidate;
                reason = MileageDecisionReason.Selected;
                continue;
            }

            // D15: "If two documents give different figures and both pass the check, the later-dated document fills".
            if (IsDocumentRank(candidate.Source)
                && IsDocumentRank(standing.Source)
                && candidate.Check != MileageCheckOutcome.Failed
                && standing.Check != MileageCheckOutcome.Failed)
            {
                var sameDate = candidate.ObservedAt.UtcDateTime.Date == standing.ObservedAt.UtcDateTime.Date;
                if (!agrees(candidate, standing))
                {
                    // D15: "if they cannot both be right, nothing fills and both are shown".
                    return new(state.ProtectStandingFromCheck ? state.Standing : null, MileageDecisionReason.ConflictingReadings);
                }
                if (sameDate)
                {
                    continue;
                }
                if (!state.ProtectStandingFromCheck && candidate.ObservedAt > standing.ObservedAt)
                {
                    standing = candidate;
                    reason = MileageDecisionReason.Selected;
                }
            }
            else
            {
                if (reason != MileageDecisionReason.Selected) reason = MileageDecisionReason.LowerRank;
            }
        }

        return new(standing, standing is not null && reason == MileageDecisionReason.NoCandidate
            ? MileageDecisionReason.LowerRank : reason);

        WorkMileageDecision CheckResolution(WorkMileageCandidate selected) =>
            state.ProtectStandingFromCheck && state.Standing is { } protectedFigure
                && GetRank(selected.Source) >= GetRank(protectedFigure.Source)
                ? new(protectedFigure, MileageDecisionReason.ConflictingReadings)
                : new(selected, MileageDecisionReason.Selected);
    }

    // D17: "it counts as a document reading (rung 2)".
    public static int GetRank(MileageCandidateSource source) => source switch
    {
        MileageCandidateSource.Staff => 1,
        MileageCandidateSource.Document => 2,
        MileageCandidateSource.Dashboard => 3,
        MileageCandidateSource.UnlabelledPhoto => 3,
        MileageCandidateSource.ExactMot => 2,
        MileageCandidateSource.PhotoLink => 4,
        MileageCandidateSource.MotEstimate => 5,
        // Our own estimate: below every other source (operator, 17 December 2026).
        MileageCandidateSource.OwnEstimate => 6,
        _ => throw new ArgumentOutOfRangeException(nameof(source))
    };

    /// <summary>
    /// Whether a figure from <paramref name="source"/> may be offered to a
    /// work whose mileage box holds <paramref name="hasMileage"/>: our own
    /// estimate never replaces a mileage the Case has, whatever the ladder
    /// would otherwise decide on its arrival (operator, 17 December 2026: "no,
    /// our own estimate should never replace the mileage"); it only fills an
    /// empty one.
    /// </summary>
    public static bool MayDecideOnArrival(MileageCandidateSource source, bool hasMileage) =>
        source != MileageCandidateSource.OwnEstimate || !hasMileage;

    /// <summary>Compares mileage units, optionally treating an unstated unit as miles.</summary>
    public static bool SameUnit(VehicleMileageUnit? left, VehicleMileageUnit? right, bool unitlessIsMiles = false) =>
        unitlessIsMiles ? (left ?? VehicleMileageUnit.Miles) == (right ?? VehicleMileageUnit.Miles) : left == right;

    private static bool IsDocumentRank(MileageCandidateSource source) =>
        source is MileageCandidateSource.Document or MileageCandidateSource.ExactMot;

    /// <summary>A figure read from a filed file: a document, or our own estimate.</summary>
    private static bool IsFiledDocument(MileageCandidateSource source) =>
        source is MileageCandidateSource.Document or MileageCandidateSource.OwnEstimate;

    private static bool IsPhoto(MileageCandidateSource source) =>
        source is MileageCandidateSource.Dashboard or MileageCandidateSource.UnlabelledPhoto;

    // D18: an instruction document without a registration may fill.
    /// <summary>Retains ASCII letters and digits and uppercases a registration.</summary>
    public static string? NormalizeRegistration(string? value) => value is null
        ? null
        : string.Concat(value.Where(char.IsAsciiLetterOrDigit)).ToUpperInvariant();

    public static bool IsForWork(WorkMileageCandidate candidate, string? registration) =>
        ((IsFiledDocument(candidate.Source) || candidate.Source == MileageCandidateSource.PhotoLink || IsPhoto(candidate.Source))
            && string.IsNullOrWhiteSpace(candidate.Registration))
        || string.Equals(NormalizeRegistration(candidate.Registration), NormalizeRegistration(registration), StringComparison.Ordinal);

}
