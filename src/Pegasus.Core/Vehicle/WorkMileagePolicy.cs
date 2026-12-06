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

        var standing = state.ProtectStandingFromCheck && state.Standing is not null
            ? state.Standing with { Check = MileageCheckOutcome.NotCheckedYet } : state.Standing;
        var reason = MileageDecisionReason.NoCandidate;
        if (standing is not null && standing.Source != MileageCandidateSource.Staff
            && !IsForWork(standing, state.Registration))
        {
            standing = null;
        }
        foreach (var original in candidates.OrderBy(item => GetRank(item.Source)))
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

            // D11: "A figure marked estimated, extrapolated or researched never fills".
            if (candidate.Source == MileageCandidateSource.Document
                && candidate.Qualifier != MileageCandidateQualifier.Reading)
            {
                if (standing is null) reason = MileageDecisionReason.NotAReading;
                continue;
            }

            if (candidate.Value is null || candidate.Unit is null)
            {
                if (standing is null) reason = MileageDecisionReason.NotAReading;
                continue;
            }
            if (!state.StaffAction && state.StaffUnit is { } staffUnit && candidate.Unit != staffUnit)
            {
                if (standing is null) reason = MileageDecisionReason.StaffUnit;
                continue;
            }

            // D2: "Leave empty, show both. Nothing fills."
            if (candidate.Check == MileageCheckOutcome.Failed
                && candidate.Source is (MileageCandidateSource.Document or MileageCandidateSource.ExactMot or MileageCandidateSource.Dashboard or MileageCandidateSource.PhotoLink)
                && (standing is null || GetRank(candidate.Source) <= GetRank(standing.Source)))
            {
                // D2: "If a dashboard reading agrees with one of them, that one fills automatically".
                var dashboards = candidates.Where(other =>
                    other.Source == MileageCandidateSource.Dashboard
                    && other.Qualifier == MileageCandidateQualifier.Reading
                    && other.Check != MileageCheckOutcome.Failed
                    && IsForWork(other, state.Registration)).ToArray();
                if (dashboards.Any(dashboard => agrees(dashboard, candidate)))
                {
                    return CheckResolution(candidate);
                }
                var estimateSide = standing is { Source: MileageCandidateSource.MotEstimate or MileageCandidateSource.ExactMot }
                    ? standing
                    : candidates.Where(other => other.Source is (MileageCandidateSource.MotEstimate or MileageCandidateSource.ExactMot)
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
            if (candidate.Source == MileageCandidateSource.Dashboard
                && candidate.Check is (MileageCheckOutcome.NotCheckedYet or MileageCheckOutcome.CannotCheck)
                && !candidates.Any(other => IsDocumentRank(other.Source)
                    && other.Qualifier == MileageCandidateQualifier.Reading
                    && other.Check != MileageCheckOutcome.Failed && IsForWork(other, state.Registration)
                    && agrees(candidate, other)))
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
        MileageCandidateSource.ExactMot => 2,
        MileageCandidateSource.PhotoLink => 4,
        MileageCandidateSource.MotEstimate => 5,
        _ => throw new ArgumentOutOfRangeException(nameof(source))
    };

    private static bool IsDocumentRank(MileageCandidateSource source) =>
        source is MileageCandidateSource.Document or MileageCandidateSource.ExactMot;

    // D18: an instruction document without a registration may fill.
    private static string? NormalizeRegistration(string? value) => value is null
        ? null
        : string.Concat(value.Where(char.IsAsciiLetterOrDigit)).ToUpperInvariant();

    private static bool IsForWork(WorkMileageCandidate candidate, string? registration) =>
        (candidate.Source == MileageCandidateSource.Document && string.IsNullOrWhiteSpace(candidate.Registration))
        || string.Equals(NormalizeRegistration(candidate.Registration), NormalizeRegistration(registration), StringComparison.Ordinal);

}
