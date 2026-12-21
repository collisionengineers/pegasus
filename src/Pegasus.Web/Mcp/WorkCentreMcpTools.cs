using System.ComponentModel;
using ModelContextProtocol.Server;
using ModelContextProtocol;
using Pegasus.Core.Operations;
using Pegasus.Core.AiWork;
using Pegasus.Core.Actors;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Workflow;
using Pegasus.Web.Presentation;
using Labels = Pegasus.Web.Presentation.OperatorLabels.WorkCentre;

namespace Pegasus.Web.Mcp;

internal sealed record WorkCentreDismissToolResult(
    Guid RecordId,
    string? OperationKey);

internal sealed record WorkCentreListRow(
    Guid RecordId,
    Guid? CaseId,
    string Reference,
    string? Detail,
    string? Kind,
    string? State,
    string? Owner,
    string? Due,
    string? Received,
    string? Action,
    string? StartedBy,
    string? Title = null,
    bool Urgent = false,
    IReadOnlyList<string>? Actions = null,
    string? Group = null,
    string? Summary = null);

internal sealed record WorkCentreListResult(
    string Tab, int Page, int? PageSize, int TotalCount, IReadOnlyList<WorkCentreListRow> Items, string? CorrelationId = null);

/// <summary>
/// Work Centre Office list and dismissal under <c>automation.cases</c>.
/// </summary>
[McpServerToolType]
internal sealed class WorkCentreMcpTools(
    DismissWorkCentreItem dismissItem,
    IGetOperationsSnapshot snapshot,
    IListRecentCases recentCases,
    IListSystemActions systemActions,
    ListWorkCentreAiJobs aiJobs,
    IAiJobQueries aiQueries,
    ICaseWorkflowConfiguration workflowConfiguration,
    IStaffAccountQueries staffAccounts,
    ICaseUrgencyStore urgency,
    AutomationMcpOptions options,
    TimeProvider timeProvider,
    AutomationMcpAuditor auditor)
{
    private static readonly string[] QueryActions = [Labels.OpenQuery, Labels.Take];
    private static readonly string[] OpenQueryActions = [Labels.OpenQuery];
    private static readonly string[] OpenCaseActions = [Labels.OpenCase];
    private const int MaximumPage = (int.MaxValue / 50) + 1;

    [McpServerTool(
        Name = "pegasus_work_centre_list",
        Title = "Work Centre",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Lists the Work Centre Office scope for staff connectors only; the Automation Actor is refused. RecordId is passed to pegasus_work_centre_dismiss. New cases does not mark the visit. AI Actions is unpaged; the other tabs have 50 rows per page.")]
    public Task<WorkCentreListResult> ListAsync(
        [Description("Tab: new-cases (default), system-actions, ai-actions or attention, exactly as written.")] string tab = "new-cases",
        [Description("Page number, 50 rows per page; AI Actions ignores it. Values below 1 use page 1.")] int page = 1,
        CancellationToken cancellationToken = default) =>
        auditor.CallAsync("pegasus_work_centre_list", "work-centre", async context =>
        {
            StaffAuthorization.Require(context.Actor, StaffAccessRight.AccessStaffApplication);
            page = Math.Max(1, page);
            if (page > MaximumPage) throw new McpException($"The page must be at most {MaximumPage}.");
            if (tab is not ("new-cases" or "system-actions" or "ai-actions" or "attention"))
                throw new McpException("The tab must be one of: new-cases, system-actions, ai-actions, attention.");
            var now = timeProvider.GetUtcNow();
            switch (tab)
            {
                case "attention":
                {
                    var data = await snapshot.ExecuteAsync(new NeedsAttentionQuery(context.Actor,
                        NeedsAttentionScope.Office, page, AsOfUtc: now), cancellationToken);
                    var rows = NeedsAttentionPresentation.Groups.SelectMany(group =>
                        data.Attention.Items.Where(item => item.Priority == group)).Select(item => new WorkCentreListRow(
                        item.Id, item.CaseId, NeedsAttentionPresentation.ReferenceLabel(item),
                        NeedsAttentionPresentation.RowSubject(item), Labels.KindChip(item.Kind), null,
                        NeedsAttentionPresentation.OwnerLabel(item), Labels.DueText(item.Due, now),
                        Labels.ReceivedAge(item.Received, now) ?? Labels.NotRecorded,
                        NeedsAttentionPresentation.ActionLabel(item), null,
                        NeedsAttentionPresentation.RowTitle(item),
                        Group: Labels.Group(item.Priority, item.Priority switch
                        {
                            NeedsAttentionPriority.Overdue => data.Attention.OverdueCount,
                            NeedsAttentionPriority.Today => data.Attention.TodayCount,
                            _ => data.Attention.LaterCount
                        }))).ToArray();
                    return await AttachUrgencyAsync(new WorkCentreListResult(Labels.NeedsAttention, data.Attention.Page,
                        data.Attention.PageSize, data.Attention.TotalCount, rows, context.TraceIdentifier), cancellationToken);
                }
                case "new-cases":
                {
                    var feed = await recentCases.ExecuteAsync(context.Actor, page, false, null, null, cancellationToken, now);
                    var rows = feed.Page.Items.Select(item => new WorkCentreListRow(item.CaseId, item.CaseId,
                        item.Reference, string.Join(" · ", new[] { item.Registration, item.Claimant, item.Principal }
                            .Where(value => !string.IsNullOrWhiteSpace(value))),
                        Labels.Arrival(item.Arrival), null, null, null, OperatorLabels.OfficeTime(item.CreatedAtUtc), null, null)).ToArray();
                    return await AttachUrgencyAsync(new WorkCentreListResult(Labels.NewCases, feed.Page.Page, feed.Page.PageSize, feed.Page.TotalCount, rows, context.TraceIdentifier), cancellationToken);
                }
                case "system-actions":
                {
                    var result = await systemActions.ExecuteAsync(context.Actor, SystemActionFilter.All, null, page, cancellationToken, now);
                    var rows = result.Items.Select(item => new WorkCentreListRow(item.RecordId, item.CaseId,
                        item.Reference, string.Join(" · ", new[] { item.Registration, item.VehicleMake, item.VehicleModel }
                            .Where(value => !string.IsNullOrWhiteSpace(value))),
                        Labels.SystemActionKindLabel(item.Kind), null, null, null,
                        OperatorLabels.OfficeTime(item.OccurredAtUtc),
                        item.Kind == SystemActionKind.QueryOpenedAutomatically ? Labels.OpenQuery : Labels.OpenCase, null,
                        Actions: item.Kind == SystemActionKind.QueryOpenedAutomatically
                            ? item.QueryUnassigned && item.QueryId is not null ? QueryActions : OpenQueryActions
                            : OpenCaseActions)).ToArray();
                    return await AttachUrgencyAsync(new WorkCentreListResult(Labels.SystemActions, result.Page, result.PageSize, result.TotalCount, rows, context.TraceIdentifier), cancellationToken);
                }
                case "ai-actions":
                {
                    var jobsTask = aiQueries.ListOpenAsync(cancellationToken);
                    var configurationTask = workflowConfiguration.GetCurrentAsync(cancellationToken);
                    await Task.WhenAll(jobsTask, configurationTask);
                    var jobs = await aiJobs.ExecuteAsync(context.Actor, await jobsTask,
                        (await configurationTask).AiDraftTargetDays, now, cancellationToken);
                    var names = await ActorDisplayNames.ResolveStaffNamesAsync(staffAccounts,
                        AiJobActions.StaffCreatorIds(jobs.Select(row => row.Job))
                            .Concat(jobs.Select(row => row.AdoptedByStaffId).OfType<Guid>()).Distinct().ToArray(), cancellationToken);
                    var rows = jobs.Select(row => new WorkCentreListRow(row.Job.JobId,
                        row.Job.SubjectKind == AiJobSubjectKind.Case ? row.Job.SubjectId : null,
                        NeedsAttentionPresentation.ReferenceLabel(row.Job.SubjectReference),
                        OperatorLabels.AiJobs.Instruction(row.Job), Labels.AiActionLabel(row.Job.Kind, row.Job.State),
                        OperatorLabels.AiJobs.State(row.Job.State),
                        null, null, OperatorLabels.OfficeTime(row.Job.CreatedAtUtc),
                        row.Draft is { Route.Length: > 0 } draft ? Labels.AiDraftAction(draft.Action.ToString()) : null,
                        AiJobActions.StartedBy(row.Job, names, options.ClientId),
                        Actions: AiActions(row), Summary: row.AdoptedByStaffId is { } adopted && names.TryGetValue(adopted, out var name) ? Labels.TakenBy(name)
                            : row.Job.State == AiJobState.Taken && row.Job.LeaseExpiresAtUtc is { } until ? Labels.TakenUntil(until)
                            : row.Job.State == AiJobState.Failed ? (string.IsNullOrWhiteSpace(row.Job.ClosureReason) ? Labels.NoReasonRecorded : row.Job.ClosureReason)
                            : null)).ToArray();
                    return await AttachUrgencyAsync(new WorkCentreListResult(Labels.AiActions, 1, null, rows.Length, rows, context.TraceIdentifier), cancellationToken);
                }
                default:
                    throw new McpException("The tab must be one of: new-cases, system-actions, ai-actions, attention.");
            }
        }, cancellationToken);

    private static List<string> AiActions(WorkCentreAiJob row)
    {
        var actions = new List<string>();
        if (row.Draft is { Route.Length: > 0 } draft) actions.Add(Labels.AiDraftAction(draft.Action.ToString()));
        if (row.Draft is not null && AiJobPolicy.CompletesByHand(row.Job)) actions.Add(OperatorLabels.AiJobs.CompleteJob);
        if (row.Job.State == AiJobState.Failed && row.Job.SubjectKind == AiJobSubjectKind.Case
            && row.Job.SubjectId is not null) actions.Add(Labels.OpenCase);
        return actions;
    }

    private async Task<WorkCentreListResult> AttachUrgencyAsync(
        WorkCentreListResult result, CancellationToken cancellationToken)
    {
        var ids = result.Items.Select(item => item.CaseId).OfType<Guid>().Distinct().ToArray();
        if (ids.Length == 0) return result;
        var urgent = await urgency.FindUrgentAsync(ids, cancellationToken);
        return result with { Items = result.Items.Select(item => item with
        {
            Urgent = item.CaseId is { } id && urgent.Contains(id)
        }).ToArray() };
    }

    [McpServerTool(
        Name = "pegasus_work_centre_dismiss",
        Title = "Dismiss a Work Centre record",
        ReadOnly = false,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Dismisses a record from the Work Centre for everyone, as a row's Dismiss does: its rows leave Needs attention, New cases, System Actions and AI Actions until the record next qualifies (the next chase falls due, the Case is held again or re-enters Review, the Triage or job changes state, the item is reopened, or a later system action is recorded on that record). The record itself does not change and there is no undo. An optional mcp:-prefixed operation key labels the call's history.")]
    public async Task<WorkCentreDismissToolResult> DismissAsync(
        [Description("The record behind the row: a Case identifier (a Triage Case's too), an Unidentified item's id (pegasus_unidentified_get), an AI job's id (pegasus_ai_job_list), or a System Action's underlying receipt, image intake or query id.")] Guid recordId,
        [Description("Optional caller key prefixed 'mcp:' that labels the call's history.")] string? operationKey = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallWithOptionalKeyAsync(
            "pegasus_work_centre_dismiss",
            AutomationMcpAuditor.Resource(recordId),
            operationKey,
            (context, key) => DismissForAsync(context, recordId, key, cancellationToken),
            cancellationToken);
    }

    private async Task<WorkCentreDismissToolResult> DismissForAsync(
        AutomationActorContext context,
        Guid recordId,
        string? key,
        CancellationToken cancellationToken)
    {
        await dismissItem.ExecuteAsync(
            new(AutomationMcpErrors.RequireId(recordId, "record identifier"), context.Actor),
            cancellationToken);
        return new WorkCentreDismissToolResult(recordId, key);
    }
}
