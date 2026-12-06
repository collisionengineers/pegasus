namespace Pegasus.Core.Vehicle;

/// <summary>Decides the working mileage from retained candidates.</summary>
public sealed class WorkMileagePolicy
{
    public WorkMileageDecision Decide(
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

        var standing = state.Standing;
        if (standing is not null && standing.Source != MileageCandidateSource.Staff
            && !IsForWork(standing, state.Registration))
        {
            standing = null;
        }
        foreach (var candidate in candidates.OrderBy(item => Rank(item.Source)))
        {
            // D15: "every system figure read for the old registration is withdrawn".
            if (candidate.Source != MileageCandidateSource.Staff
                && !IsForWork(candidate, state.Registration))
            {
                continue;
            }

            // D11: "A figure marked estimated, extrapolated or researched never fills".
            if (candidate.Source == MileageCandidateSource.Document
                && candidate.Qualifier != MileageCandidateQualifier.Reading)
            {
                continue;
            }

            if (candidate.Value is null || candidate.Unit is null)
            {
                continue;
            }

            // D2: "Leave empty, show both. Nothing fills."
            if (candidate.Check == MileageCheckOutcome.Failed
                && candidate.Source is (MileageCandidateSource.Document or MileageCandidateSource.Dashboard or MileageCandidateSource.PhotoLink)
                && (standing is null || Rank(candidate.Source) <= Rank(standing.Source)))
            {
                return new(null, MileageDecisionReason.ConflictingReadings);
            }

            // D10: "A machine-read dashboard figure does not fill on its own when nothing can check it".
            if (candidate.Source == MileageCandidateSource.Dashboard
                && candidate.Check is (MileageCheckOutcome.NotCheckedYet or MileageCheckOutcome.CannotCheck)
                && !candidates.Any(other => other.Source == MileageCandidateSource.Document
                    && other.Qualifier == MileageCandidateQualifier.Reading && agrees(candidate, other)))
            {
                continue;
            }

            if (standing is null || Rank(candidate.Source) < Rank(standing.Source)
                || (state.StaffAction && candidate.Source == MileageCandidateSource.Staff))
            {
                standing = candidate;
                continue;
            }

            // D15: "If two documents give different figures and both pass the check, the later-dated document fills".
            if (candidate.Source == MileageCandidateSource.Document
                && standing.Source == MileageCandidateSource.Document
                && candidate.Check == MileageCheckOutcome.Passed
                && standing.Check == MileageCheckOutcome.Passed)
            {
                if (!agrees(candidate, standing))
                {
                    // D15: "if they cannot both be right, nothing fills and both are shown".
                    return new(null, MileageDecisionReason.ConflictingReadings);
                }
                if (candidate.ObservedAt > standing.ObservedAt)
                {
                    standing = candidate;
                }
            }
        }

        return standing is null
            ? new(null, MileageDecisionReason.NoCandidate)
            : new(standing, MileageDecisionReason.Selected);
    }

    // Lead's interim: an exact MOT is above the customer's guess and below a dashboard.
    private static int Rank(MileageCandidateSource source) => source switch
    {
        MileageCandidateSource.Staff => 1,
        MileageCandidateSource.Document => 2,
        MileageCandidateSource.Dashboard => 3,
        MileageCandidateSource.ExactMot => ExactMotRank(),
        MileageCandidateSource.PhotoLink => 5,
        MileageCandidateSource.MotEstimate => 6,
        _ => throw new ArgumentOutOfRangeException(nameof(source))
    };

    private static int ExactMotRank() => 4;

    // Lead's interim: an instruction document without a registration may fill.
    private static string? NormalizeRegistration(string? value) => value is null
        ? null
        : string.Concat(value.Where(character => !char.IsWhiteSpace(character))).ToUpperInvariant();

    private static bool IsForWork(WorkMileageCandidate candidate, string? registration) =>
        (candidate.Source == MileageCandidateSource.Document && string.IsNullOrWhiteSpace(candidate.Registration))
        || string.Equals(NormalizeRegistration(candidate.Registration), NormalizeRegistration(registration), StringComparison.Ordinal);

}
