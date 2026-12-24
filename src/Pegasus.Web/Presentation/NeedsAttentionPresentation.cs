using Pegasus.Core.Operations;
using Labels = Pegasus.Web.Presentation.OperatorLabels.WorkCentre;

namespace Pegasus.Web.Presentation;

/// <summary>
/// The one mapping from a needs-attention row to what the Work Centre shows for
/// it: the kind chip and its query slug, the row's title and second line, the
/// Today pane's facts and the next permitted action's words. Core carries the
/// recorded facts; this turns them into the v26 row (Work Centre D2, P1–P6).
/// </summary>
public static class NeedsAttentionPresentation
{
    /// <summary>The kind chips in the mockup's order (P3); With Engineer beside Unassigned (v41 W8).</summary>
    public static readonly IReadOnlyList<NeedsAttentionKind> ChipOrder =
    [
        NeedsAttentionKind.CaseChase,
        NeedsAttentionKind.HeldDecision,
        NeedsAttentionKind.ReviewCase,
        NeedsAttentionKind.UnassignedEngineer,
        NeedsAttentionKind.WithEngineer,
        NeedsAttentionKind.Query,
        NeedsAttentionKind.VehicleImagesPaired,
        NeedsAttentionKind.Unidentified,
        NeedsAttentionKind.Triage,
        NeedsAttentionKind.OpenTasks,
        NeedsAttentionKind.AiDraft
    ];

    /// <summary>
    /// The chips a scope draws: those of the kinds it lists, so the With
    /// Engineer chip is Mine's alone (#1213, v41 W8).
    /// </summary>
    public static IEnumerable<NeedsAttentionKind> ChipsFor(NeedsAttentionScope scope) =>
        ChipOrder.Where(kind => NeedsAttentionPolicy.Holds(scope, kind));

    /// <summary>The due-day groups in list order (P1).</summary>
    public static readonly IReadOnlyList<NeedsAttentionPriority> Groups =
    [
        NeedsAttentionPriority.Overdue,
        NeedsAttentionPriority.Today,
        NeedsAttentionPriority.Normal
    ];

    public static string KindSlug(NeedsAttentionKind kind) => kind switch
    {
        NeedsAttentionKind.CaseChase => "case",
        NeedsAttentionKind.HeldDecision => "held",
        NeedsAttentionKind.ReviewCase => "review",
        NeedsAttentionKind.UnassignedEngineer => "unassigned",
        NeedsAttentionKind.WithEngineer => "with-engineer",
        NeedsAttentionKind.VehicleImagesPaired => "images",
        NeedsAttentionKind.Unidentified => "unidentified",
        NeedsAttentionKind.Triage => "triage",
        NeedsAttentionKind.OpenTasks => "tasks",
        NeedsAttentionKind.Query => "query",
        NeedsAttentionKind.AiDraft => "ai",
        _ => kind.ToString().ToLowerInvariant()
    };

    /// <summary>The kinds a query string names, in chip order; unknown slugs are ignored.</summary>
    public static IReadOnlyList<NeedsAttentionKind> ParseKinds(IEnumerable<string>? slugs)
    {
        var named = (slugs ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return ChipOrder.Where(kind => named.Contains(KindSlug(kind))).ToArray();
    }

    /// <summary>The next permitted action's words (P4).</summary>
    public static string ActionLabel(NeedsAttentionItem item) => item.Kind switch
    {
        NeedsAttentionKind.Triage => "Open Triage",
        NeedsAttentionKind.Unidentified => "Review source",
        NeedsAttentionKind.AiDraft => Labels.AiDraftAction(item.Source),
        NeedsAttentionKind.ReviewCase => "Review Case",
        NeedsAttentionKind.UnassignedEngineer => Labels.AssignEngineer,
        NeedsAttentionKind.OpenTasks => Labels.OpenTasks,
        NeedsAttentionKind.Query => Labels.OpenQuery,
        _ => Labels.OpenCase
    };

    /// <summary>
    /// The row's reference. A queue pass names no record, so its Core subject
    /// token is printed as the operator's words for the queue.
    /// </summary>
    public static string ReferenceLabel(NeedsAttentionItem item) => ReferenceLabel(item.Reference);

    /// <summary>The same rule for any row that names a record by reference, such as an AI job's subject.</summary>
    public static string ReferenceLabel(string reference) =>
        reference == Pegasus.Core.AiWork.AiJobPolicy.QueueSubjectReference
            ? OperatorLabels.AiJobs.QueueRecord
            : reference;

    /// <summary>
    /// The recorded title. An AI draft records its kind as the Core enum name,
    /// so it is labelled; every other kind's title is already operator text.
    /// </summary>
    public static string TitleLabel(NeedsAttentionItem item) =>
        item.Kind == NeedsAttentionKind.AiDraft
            ? OperatorLabels.Humanise(item.Title)
            : item.Title;

    /// <summary>What needs doing: the row's bold line.</summary>
    public static string RowTitle(NeedsAttentionItem item) => item.Kind switch
    {
        NeedsAttentionKind.CaseChase => string.IsNullOrWhiteSpace(item.Title)
            ? OperatorLabels.ChaseState(item.Reason)
            : item.Title,
        NeedsAttentionKind.HeldDecision => "Held decision",
        NeedsAttentionKind.ReviewCase => "Review Case",
        NeedsAttentionKind.UnassignedEngineer => Labels.AssignEngineer,
        NeedsAttentionKind.WithEngineer => Labels.WithEngineer,
        NeedsAttentionKind.VehicleImagesPaired => Labels.VehicleImagesPaired,
        NeedsAttentionKind.Unidentified => OperatorLabels.UnidentifiedReason(item.Reason),
        NeedsAttentionKind.Triage => Labels.TriageTitle(item.Reason),
        NeedsAttentionKind.AiDraft => Labels.AiDraftTitle(item.Title),
        NeedsAttentionKind.OpenTasks => Labels.OpenTasksTitle(item.Reason, item.MoreCount),
        _ => item.Title
    };

    /// <summary>
    /// The row's subject, printed under the reference in the ledger's Record
    /// column; null when the row has none beyond its reference.
    /// </summary>
    public static string? RowSubject(NeedsAttentionItem item)
    {
        var subject = item.Kind switch
        {
            NeedsAttentionKind.CaseChase => null,
            NeedsAttentionKind.AiDraft => item.Detail,
            _ => item.Title
        };
        return !string.IsNullOrWhiteSpace(subject)
            && !string.Equals(subject, item.Reference, StringComparison.OrdinalIgnoreCase)
                ? subject
                : null;
    }

    public static string OwnerLabel(NeedsAttentionItem item) =>
        item.Owner;

    public static string DueTone(NeedsAttentionPriority priority) => priority switch
    {
        NeedsAttentionPriority.Overdue => "overdue",
        NeedsAttentionPriority.Today => "today",
        _ => "later"
    };

    /// <summary>The expanded row's six facts.</summary>
    public static IReadOnlyList<WorkCentreFact> Facts(NeedsAttentionItem item, DateTimeOffset now)
    {
        var subject = item.Kind switch
        {
            NeedsAttentionKind.HeldDecision => new WorkCentreFact("Claimant", item.Title),
            NeedsAttentionKind.ReviewCase or NeedsAttentionKind.UnassignedEngineer or NeedsAttentionKind.OpenTasks
                or NeedsAttentionKind.WithEngineer =>
                new WorkCentreFact("Vehicle", item.Title),
            NeedsAttentionKind.Unidentified => new WorkCentreFact("Source", item.Title),
            NeedsAttentionKind.Triage => new WorkCentreFact("Registration", item.Title, Mono: true),
            NeedsAttentionKind.VehicleImagesPaired => new WorkCentreFact("Image reference", item.Title, Mono: true),
            NeedsAttentionKind.AiDraft => new WorkCentreFact("Job", TitleLabel(item)),
            _ => new WorkCentreFact("Missing", item.Title)
        };
        var second = item.Kind switch
        {
            NeedsAttentionKind.HeldDecision or NeedsAttentionKind.ReviewCase or NeedsAttentionKind.UnassignedEngineer
                or NeedsAttentionKind.VehicleImagesPaired or NeedsAttentionKind.OpenTasks
                or NeedsAttentionKind.WithEngineer =>
                new WorkCentreFact("Principal", item.Detail),
            NeedsAttentionKind.Unidentified => new WorkCentreFact("Sender", item.Detail),
            NeedsAttentionKind.AiDraft => new WorkCentreFact("Instruction", item.Detail),
            NeedsAttentionKind.Triage => new WorkCentreFact("State", Labels.TriageTitle(item.Reason)),
            _ => new WorkCentreFact("Chase", OperatorLabels.ChaseState(item.Reason))
        };
        return
        [
            new WorkCentreFact("Reference", ReferenceLabel(item), Mono: true),
            subject,
            second,
            new WorkCentreFact("Owner", OwnerLabel(item)),
            new WorkCentreFact("Due", Labels.DueText(item.Due, now)),
            CarriesInstructionDate(item.Kind)
                ? new WorkCentreFact(CaseWorkspaceLabels.Frame.InstructionDate, Labels.ReceivedAge(item.Received, now))
                : new WorkCentreFact(Labels.Received, Labels.ReceivedText(item.Received, now))
        ];
    }

    /// <summary>
    /// The kinds whose Received is the Case's own Instruction date; the others'
    /// is when their task, query, images, draft or item came in.
    /// </summary>
    private static bool CarriesInstructionDate(NeedsAttentionKind kind) =>
        kind is NeedsAttentionKind.HeldDecision or NeedsAttentionKind.ReviewCase
            or NeedsAttentionKind.UnassignedEngineer or NeedsAttentionKind.WithEngineer;
}

/// <summary>One fact on the expanded row; an empty value reads "Not recorded".</summary>
public sealed record WorkCentreFact(string Label, string? Value, bool Mono = false);
