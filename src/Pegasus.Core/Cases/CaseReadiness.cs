using System.Linq.Expressions;
using Pegasus.Core.Intake;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Cases;

/// <summary>Each thing a Case can be missing, in the order they are named.</summary>
public enum CaseReadinessItemKey
{
    DocumentStorage,
    OriginalReport,
    ClaimantName,
    ClaimNumber,
    VehicleRegistration,
    VehicleMake,
    VehicleModel,
    VehicleMileage,
    IncidentDate,
    InspectionAddress,
    Images,
    ExternalEstimate
}

/// <summary>
/// What a Case's readiness is decided from: its stored facts, read from its
/// primary work, and the switches of its Principal's workflow profile. Every
/// member is stated by whoever builds one, in a query's projection or from
/// tracked rows, so neither can leave one out.
/// </summary>
public sealed record CaseReadinessFacts
{
    public required Guid CaseId { get; init; }

    /// <summary>The Case is being created or stands at Not ready.</summary>
    public required bool OnTheWayIn { get; init; }

    /// <summary>Its first filing failed and has not been confirmed since. A pending one has not failed.</summary>
    public required bool StorageFailed { get; init; }

    /// <summary>It is an Audit whose original report is missing (<c>OriginalReportPolicy.IsMissing</c>).</summary>
    public required bool OriginalReportMissing { get; init; }

    /// <summary>
    /// The instruction has been complete once. From then on, only the
    /// registration and the mileage are asked for again, and on the way in the
    /// make and the model with them.
    /// </summary>
    public required bool InstructionComplete { get; init; }

    /// <summary>False on a one-off for a private customer, which has no claim number.</summary>
    public required bool HasClaimNumberToGive { get; init; }

    public required bool ClaimantNameRecorded { get; init; }
    public required bool ClaimNumberRecorded { get; init; }
    public required bool VehicleRegistrationRecorded { get; init; }
    public required bool VehicleMakeRecorded { get; init; }
    public required bool VehicleModelRecorded { get; init; }
    public required bool VehicleMileageRecorded { get; init; }
    public required bool IncidentDateRecorded { get; init; }
    public required bool InspectionAddressRecorded { get; init; }
    public required bool ImagesComplete { get; init; }

    /// <summary>A Garage authorisation and invoice Audit with no confirmed External estimate.</summary>
    public required bool ExternalEstimateAwaited { get; init; }

    public required Guid ProfileId { get; init; }
    public required int ProfileVersion { get; init; }
    public required WorkflowProfileRequirements Requires { get; init; }
}

/// <param name="Name">What staff and the connector read.</param>
/// <param name="CaseDataFieldName">The Case field that answers it, where one does.</param>
/// <param name="Holds">
/// Whether the Case waits at Not ready for it. A missing original report is
/// named and holds nothing.
/// </param>
public sealed record CaseReadinessItem(
    CaseReadinessItemKey Key,
    string Name,
    string? CaseDataFieldName,
    bool Holds)
{
    /// <summary>
    /// The item as a heading of its own. The two that are statements already
    /// stand as they are.
    /// </summary>
    public string Title => Key is CaseReadinessItemKey.DocumentStorage or CaseReadinessItemKey.OriginalReport
        ? Name
        : $"{Name} missing";
}

/// <param name="Missing">Everything missing, in order, whether or not it holds the Case.</param>
/// <param name="PolicyKey">The profile that was read, as the Case records it.</param>
public sealed record CaseReadinessEvaluation(
    IReadOnlyList<CaseReadinessItem> Missing,
    string PolicyKey,
    int PolicyVersion)
{
    /// <summary>Nothing missing holds the Case, so one at Not ready may enter Review.</summary>
    public bool NothingHolds => !Missing.Any(item => item.Holds);

    /// <summary>Whether the named item is missing.</summary>
    public bool Lacks(CaseReadinessItemKey key) => Missing.Any(item => item.Key == key);

    /// <summary>
    /// Everything missing as one line, as every list names it: "Vehicle
    /// mileage, date of incident and images". Null when nothing is missing.
    /// </summary>
    public string? MissingText
    {
        get
        {
            var names = Missing
                .Select((item, index) => index == 0
                    ? item.Name
                    : char.ToLowerInvariant(item.Name[0]) + item.Name[1..])
                .ToArray();
            return names switch
            {
                [] => null,
                [var only] => only,
                [.. var others, var last] => $"{string.Join(", ", others)} and {last}"
            };
        }
    }

    public bool Equals(CaseReadinessEvaluation? other) =>
        other is not null
        && PolicyKey == other.PolicyKey
        && PolicyVersion == other.PolicyVersion
        && Missing.SequenceEqual(other.Missing);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(PolicyKey);
        hash.Add(PolicyVersion);
        foreach (var item in Missing)
        {
            hash.Add(item);
        }

        return hash.ToHashCode();
    }
}

/// <summary>
/// What each of the named Cases is missing now, in one read. Every list that
/// names it asks here.
/// </summary>
public interface ICaseReadinessQueries
{
    /// <returns>One entry for each Case that exists.</returns>
    Task<IReadOnlyDictionary<Guid, CaseReadinessEvaluation>> GetAsync(
        IReadOnlyCollection<Guid> caseIds,
        CancellationToken cancellationToken);
}

/// <summary>
/// The one decision of what a Case is missing. Which items are asked for is
/// the Principal's workflow profile's to say; a failed storage and a garage
/// Audit's External estimate have no switch.
/// </summary>
public static class CaseReadiness
{
    /// <summary>What a list says is missing on a Case at Not ready that lacks nothing.</summary>
    public const string NothingMissing = "Review pending";

    // Each condition is stated once, here: a query filters by it and Evaluate runs it.
    private static readonly Rule[] Rules =
    [
        new(new(CaseReadinessItemKey.DocumentStorage, "Document storage failed", null, Holds: true),
            facts => facts.StorageFailed),
        new(new(CaseReadinessItemKey.OriginalReport, "Original report missing", null, Holds: false),
            facts => facts.OriginalReportMissing),
        new(Field(CaseReadinessItemKey.ClaimantName, CaseDataFieldNames.ClaimantName),
            facts => facts.Requires.ClaimantName && !facts.InstructionComplete && !facts.ClaimantNameRecorded),
        new(Field(CaseReadinessItemKey.ClaimNumber, CaseDataFieldNames.ClaimNumber),
            facts => facts.Requires.ClaimNumber && !facts.InstructionComplete && !facts.ClaimNumberRecorded
                && facts.HasClaimNumberToGive),
        new(Field(CaseReadinessItemKey.VehicleRegistration, CaseDataFieldNames.VehicleRegistration),
            facts => facts.Requires.VehicleRegistration && !facts.VehicleRegistrationRecorded),
        new(Field(CaseReadinessItemKey.VehicleMake, CaseDataFieldNames.VehicleMake),
            facts => facts.Requires.VehicleMake && (facts.OnTheWayIn || !facts.InstructionComplete)
                && !facts.VehicleMakeRecorded),
        new(Field(CaseReadinessItemKey.VehicleModel, CaseDataFieldNames.VehicleModel),
            facts => facts.Requires.VehicleModel && (facts.OnTheWayIn || !facts.InstructionComplete)
                && !facts.VehicleModelRecorded),
        new(Field(CaseReadinessItemKey.VehicleMileage, CaseDataFieldNames.VehicleMileage),
            facts => facts.Requires.VehicleMileage && !facts.VehicleMileageRecorded),
        new(Field(CaseReadinessItemKey.IncidentDate, CaseDataFieldNames.IncidentDate),
            facts => facts.Requires.IncidentDate && !facts.InstructionComplete && !facts.IncidentDateRecorded),
        new(Field(CaseReadinessItemKey.InspectionAddress, CaseDataFieldNames.InspectionAddress),
            facts => facts.Requires.InspectionAddress && !facts.InstructionComplete
                && !facts.InspectionAddressRecorded),
        new(new(CaseReadinessItemKey.Images, "Images", null, Holds: true),
            facts => facts.Requires.Images && !facts.ImagesComplete),
        new(new(CaseReadinessItemKey.ExternalEstimate, "External estimate", null, Holds: true),
            facts => facts.OnTheWayIn && facts.ExternalEstimateAwaited)
    ];

    private static readonly (CaseReadinessItem Item, Func<CaseReadinessFacts, bool> IsMissing)[] Compiled =
        [.. Rules.Select(rule => (rule.Item, rule.IsMissing.Compile()))];

    /// <summary>Everything a Case can be missing, in the order it is named.</summary>
    public static IReadOnlyList<CaseReadinessItem> Items { get; } = [.. Rules.Select(rule => rule.Item)];

    /// <summary>
    /// That nothing holds the Case: every holding item's condition, negated
    /// and joined, for a query to filter by.
    /// </summary>
    public static Expression<Func<CaseReadinessFacts, bool>> NothingHolds { get; } = JoinHolding(everyItem: false);

    /// <summary>
    /// That nothing would hold the Case were every switch on: no item it lacks
    /// was let go by its profile. Every such Case passes <see cref="NothingHolds"/>.
    /// </summary>
    public static Expression<Func<CaseReadinessFacts, bool>> NothingHoldsUnderAnyProfile { get; } =
        JoinHolding(everyItem: true);

    public static CaseReadinessEvaluation Evaluate(CaseReadinessFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (facts.ProfileId == Guid.Empty || facts.ProfileVersion < 1)
        {
            throw new InvalidOperationException("The Case's workflow profile identity is invalid.");
        }

        return new(
            [.. Compiled.Where(rule => rule.IsMissing(facts)).Select(rule => rule.Item)],
            WorkflowProfile.PolicyKeyOf(facts.ProfileId),
            facts.ProfileVersion);
    }

    /// <summary>An item a Case field answers, named as every list of missing items names it.</summary>
    private static CaseReadinessItem Field(CaseReadinessItemKey key, string caseDataFieldName) =>
        new(key,
            InstructionDraftFields.All.Single(field => field.CaseDataFieldName == caseDataFieldName).CaseLabel,
            caseDataFieldName,
            Holds: true);

    private static Expression<Func<CaseReadinessFacts, bool>> JoinHolding(bool everyItem)
    {
        var facts = Expression.Parameter(typeof(CaseReadinessFacts), "facts");
        Expression? body = null;
        foreach (var rule in Rules.Where(rule => rule.Item.Holds))
        {
            var clear = Expression.Not(
                new ReplaceParameter(rule.IsMissing.Parameters[0], facts).Visit(rule.IsMissing.Body));
            body = body is null ? clear : Expression.AndAlso(body, clear);
        }

        return Expression.Lambda<Func<CaseReadinessFacts, bool>>(
            everyItem ? new EverySwitchOn().Visit(body!) : body!, facts);
    }

    private sealed record Rule(CaseReadinessItem Item, Expression<Func<CaseReadinessFacts, bool>> IsMissing);

    private sealed class ReplaceParameter(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) =>
            node == from ? to : base.VisitParameter(node);
    }

    private sealed class EverySwitchOn : ExpressionVisitor
    {
        protected override Expression VisitMember(MemberExpression node) =>
            node.Member.DeclaringType == typeof(WorkflowProfileRequirements)
                ? Expression.Constant(true)
                : base.VisitMember(node);
    }
}
