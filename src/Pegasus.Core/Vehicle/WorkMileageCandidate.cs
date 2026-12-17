namespace Pegasus.Core.Vehicle;

/// <summary>One independently sourced figure for one work.</summary>
/// <remarks>
/// <see cref="PickOnly"/> marks a reading the instruction printed that was
/// kept on the Case only so staff can pick it from the Mileage source list
/// (operator, 7 December 2026: readings not used are stored on the Case,
/// listed, and never fill). The ladder never stands on it, and it neither
/// corroborates nor conflicts.
/// </remarks>
public sealed record WorkMileageCandidate(
    Guid Id,
    MileageCandidateSource Source,
    long? Value,
    VehicleMileageUnit? Unit,
    DateTimeOffset ObservedAt,
    string? Registration,
    MileageCandidateQualifier Qualifier,
    MileageCheckOutcome Check,
    bool ArrivedWithInstruction = false,
    bool PickOnly = false);

public enum MileageCandidateSource
{
    Staff,
    Document,
    Dashboard,
    UnlabelledPhoto,
    ExactMot,
    PhotoLink,
    MotEstimate,

    /// <summary>
    /// A figure read from one of our own estimates (a file typed CeEstimate).
    /// It fills only an empty mileage, and every other source ranks above it
    /// (operator, 17 December 2026: "our own estimate should never replace
    /// the mileage").
    /// </summary>
    OwnEstimate
}

public enum MileageCandidateQualifier
{
    Reading,
    Estimated,
    Extrapolated,
    Researched,
    NotReading,
    Zero,
    Blank
}

public enum MileageCheckOutcome
{
    NotCheckedYet,
    Passed,
    Failed,
    CannotCheck
}

public enum MileageDecisionReason
{
    None,
    StaffCleared,
    StaffValue,
    StaffUnit,
    ReportSent,
    NoCandidate,
    NotAReading,
    DifferentRegistration,
    UncheckedDashboard,
    ConflictingReadings,
    LookupUnavailable,
    NoMotHistory,
    NoUsableReadings,
    QualifiedRange,
    BeforeFirstReading,
    BetweenOdometers,
    UnconfirmedDrop,
    LatestRise,
    RangeWithoutReason,
    ReadingOlderThanLimit,
    AbstentionWithoutReason,
    SingleReadingLifetimeProjection,
    RangeWiderThanLimit,
    LowerRank,
    Selected,
    StaffPicked
}

public sealed record WorkMileageState(
    WorkMileageCandidate? Standing,
    bool StaffCleared,
    bool ReportSent,
    string? Registration,
    bool StaffAction = false,
    VehicleMileageUnit? StaffUnit = null,
    bool ProtectStandingFromCheck = false);

public sealed record WorkMileageDecision(
    WorkMileageCandidate? Standing,
    MileageDecisionReason Reason);
