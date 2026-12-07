namespace Pegasus.Infrastructure.Persistence;

/// <summary>An immutable mileage source occurrence on one work.</summary>
internal sealed class WorkMileageCandidateEntity
{
    public Guid Id { get; set; }
    public Guid WorkId { get; set; }
    public required string SourceKind { get; set; }
    public int Rank { get; set; }
    public required string SourceIdentity { get; set; }
    public string? DataSourceKind { get; set; }
    public string? DataSourceLabel { get; set; }
    public required string Occurrence { get; set; }
    public long? Value { get; set; }
    public string? Unit { get; set; }
    public string? RawText { get; set; }
    public DateTimeOffset ObservedAtUtc { get; set; }
    public string? ReadingDateSource { get; set; }
    public required string Qualifier { get; set; }
    public string? Registration { get; set; }
    public bool ArrivedWithInstruction { get; set; }
    public required string PolicyKey { get; set; }
    public int PolicyVersion { get; set; }

    /// <summary>A reading kept only to be picked from the Mileage source list; it never fills.</summary>
    public bool PickOnly { get; set; }

    /// <summary>On a staff row: the candidate staff picked from the Mileage source list.</summary>
    public Guid? PickedCandidateId { get; set; }
}

/// <summary>One assessment of a candidate; rechecks append rather than change the source.</summary>
internal sealed class WorkMileageDecisionEntity
{
    public Guid Id { get; set; }
    public Guid CandidateId { get; set; }
    public int Sequence { get; set; }
    public required string CheckOutcome { get; set; }
    public string? CheckReason { get; set; }
    public string? CheckVerdict { get; set; }
    public long? FloorMiles { get; set; }
    public long? CeilingMiles { get; set; }
    public Guid? ObservationId { get; set; }
    public required string Decision { get; set; }
    public string? DecisionReason { get; set; }
    public DateTimeOffset DecidedAtUtc { get; set; }
}

/// <summary>A reason the work's mileage box has no accepted figure.</summary>
internal sealed class WorkMileageEmptyStateEntity
{
    public Guid Id { get; set; }
    public Guid WorkId { get; set; }
    public required string Reason { get; set; }
    public DateTimeOffset RecordedAtUtc { get; set; }
}
