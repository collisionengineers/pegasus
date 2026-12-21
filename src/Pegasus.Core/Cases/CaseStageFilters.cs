using Pegasus.Core.Lifecycle;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Cases;

/// <summary>
/// One choice of the Case stage filter: the states it finds and, where the
/// stage is decided by the open-query mark rather than the state alone, which
/// mark.
/// </summary>
public sealed record CaseStageFilterOption(
    string Key,
    IReadOnlyList<CaseLifecycleState> States,
    bool? HasOpenQuery = null);

/// <summary>
/// The stages a Case can be filtered by, in workflow order: one per stage word.
/// Report sent is a Case with no open query; Query is any open Case with one;
/// Closed is every closed disposition. The Cases and Search pages and the
/// Automation connector read this one list; the page adds each choice's label.
/// </summary>
public static class CaseStageFilters
{
    /// <summary>The key of the open-query stage.</summary>
    public const string QueryKey = "Query";

    /// <summary>The key of the closed stage.</summary>
    public const string ClosedKey = "Closed";

    public static IReadOnlyList<CaseStageFilterOption> Options { get; } =
    [
        new(nameof(CaseLifecycleState.NotReady), [CaseLifecycleState.NotReady]),
        new(nameof(CaseLifecycleState.Review), [CaseLifecycleState.Review]),
        new(nameof(CaseLifecycleState.ReportPreparation), [CaseLifecycleState.ReportPreparation]),
        new(nameof(CaseLifecycleState.ReportSent), [CaseLifecycleState.ReportSent], HasOpenQuery: false),
        new(QueryKey, Enum.GetValues<CaseLifecycleState>().Where(state => !CaseLifecycleRules.IsTerminal(state)).ToArray(), HasOpenQuery: true),
        new(nameof(CaseLifecycleState.Held), [CaseLifecycleState.Held]),
        new(ClosedKey, Enum.GetValues<CaseLifecycleState>().Where(CaseLifecycleRules.IsTerminal).ToArray())
    ];

    /// <summary>The option a filter value names, or null for none or an unknown key.</summary>
    public static CaseStageFilterOption? Find(string? key) =>
        string.IsNullOrWhiteSpace(key)
            ? null
            : Options.FirstOrDefault(option => string.Equals(option.Key, key.Trim(), StringComparison.OrdinalIgnoreCase));
}
