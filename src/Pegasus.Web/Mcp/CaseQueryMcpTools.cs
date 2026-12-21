using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Workflow;

namespace Pegasus.Web.Mcp;

internal sealed record CaseQueryToolResult(
    string Action,
    Guid? QueryId,
    Guid? CaseId,
    long? CaseVersion,
    bool? HasOpenQuery,
    string OperationKey,
    string? CategoryType = null,
    string? Category = null);

/// <summary>
/// Automation Actor query acts: open, mark done, reopen, assign and change category,
/// through the same Core commands as the Case page. No edit lease, expected
/// version or reason. Reopen honours <see cref="CaseQueryRules.CanReopen"/>.
/// </summary>
[McpServerToolType]
internal sealed class CaseQueryMcpTools(
    IOpenCaseQuery openQuery,
    IMarkCaseQueryDone markDone,
    IReopenCaseQuery reopenQuery,
    IAssignCaseQuery assignQuery,
    IChangeCaseQueryCategory changeCategory,
    ICaseWorkflowQueries workflows,
    AutomationMcpAuditor auditor)
{
    private static readonly string[] Actions = ["open", "mark_done", "reopen", "assign", "change_category"];

    internal const string CategoryTypeDescription =
        "Query category type: TpiQuery (TPI Query), ClientQuery (Client Query — the claimant's query) or Miscellaneous.";

    internal const string CategoryDescription =
        "Query category: for TpiQuery one of Pav, Salvage, RepairCosts or Consistency; for ClientQuery one of Pav, Salvage or RepairCosts; omit for Miscellaneous.";

    [McpServerTool(
        Name = "pegasus_case_query",
        Title = "Act on a case query",
        ReadOnly = false,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("One query act, as on the Case page, with no edit lease, expected version or reason. open logs a query (channel one of Email, Phone, WhatsApp or Other, required categoryType and category unless Miscellaneous, optional details); a query on a linked message is pegasus_mail_open_query. A new query is Unassigned. mark_done closes one open query. reopen reopens one Done query while the Case is not archived or closed. assign sets the assignee (assigneeStaffId) or Unassigned when omitted. change_category updates the category of an open or Done query on a non-archived Case (required categoryType and category unless Miscellaneous). Needs a mcp:-prefixed operation key.")]
    public async Task<CaseQueryToolResult> ActAsync(
        [Description("open, mark_done, reopen, assign or change_category.")] string action,
        [Description(AutomationToolText.OperationKey)] string operationKey,
        [Description("open: the Case.")] Guid? caseId = null,
        [Description("mark_done, reopen, assign and change_category: the query.")] Guid? queryId = null,
        [Description("open of a logged query: Email, Phone, WhatsApp or Other.")] string? channel = null,
        [Description("open of a logged query: what the query is.")] string? details = null,
        [Description("assign: the staff identifier, from pegasus_vocabulary_get staff, or omit for Unassigned.")] Guid? assigneeStaffId = null,
        [Description("open and change_category: " + CategoryTypeDescription)] string? categoryType = null,
        [Description("open and change_category: " + CategoryDescription)] string? category = null,
        CancellationToken cancellationToken = default)
    {
        var subject = (queryId ?? caseId ?? Guid.Empty).ToString("D");
        return await auditor.CallAsync(
            "pegasus_case_query",
            subject,
            operationKey,
            async (context, key) =>
            {
                var verb = action?.Trim() ?? string.Empty;
                if (!Actions.Contains(verb, StringComparer.Ordinal))
                {
                    throw new McpException("The action must be one of: " + string.Join(", ", Actions) + ".");
                }

                var actor = context.Actor;
                switch (verb)
                {
                    case "open":
                    {
                        var id = AutomationMcpErrors.RequireId(caseId ?? Guid.Empty, "case identifier");
                        var parsedChannel = ParseChannel(channel);
                        var (parsedType, parsedCategory) = ParseCategory(categoryType, category);
                        var opened = await openQuery.ExecuteAsync(
                            new(id, actor, key, null, parsedChannel, details, parsedType, parsedCategory),
                            cancellationToken);
                        var workflow = await workflows.GetAsync(id, cancellationToken);
                        return new CaseQueryToolResult(
                            verb, opened, id, workflow?.Version, workflow?.HasOpenQuery, key,
                            parsedType.ToString(), parsedCategory?.ToString());
                    }
                    case "mark_done":
                    {
                        var id = AutomationMcpErrors.RequireId(queryId ?? Guid.Empty, "query identifier");
                        var workflow = await markDone.ExecuteAsync(new(id, actor, key), cancellationToken);
                        return Result(verb, id, workflow, key);
                    }
                    case "reopen":
                    {
                        var id = AutomationMcpErrors.RequireId(queryId ?? Guid.Empty, "query identifier");
                        var workflow = await reopenQuery.ExecuteAsync(new(id, actor, key), cancellationToken);
                        return Result(verb, id, workflow, key);
                    }
                    case "change_category":
                    {
                        var id = AutomationMcpErrors.RequireId(queryId ?? Guid.Empty, "query identifier");
                        var (parsedType, parsedCategory) = ParseCategory(categoryType, category);
                        var workflow = await changeCategory.ExecuteAsync(
                            new(id, actor, key, parsedType, parsedCategory),
                            cancellationToken);
                        return Result(verb, id, workflow, key, parsedType.ToString(), parsedCategory?.ToString());
                    }
                    default:
                    {
                        var id = AutomationMcpErrors.RequireId(queryId ?? Guid.Empty, "query identifier");
                        if (assigneeStaffId == Guid.Empty)
                        {
                            throw new McpException("An assignee identifier is required.");
                        }

                        var workflow = await assignQuery.ExecuteAsync(
                            new(id, actor, key, assigneeStaffId),
                            cancellationToken);
                        return Result(verb, id, workflow, key);
                    }
                }
            },
            cancellationToken);
    }

    private static CaseQueryToolResult Result(
        string action,
        Guid queryId,
        CaseWorkflowRecord workflow,
        string key,
        string? categoryType = null,
        string? category = null) =>
        new(action, queryId, workflow.CaseId, workflow.Version, workflow.HasOpenQuery, key, categoryType, category);

    private static CaseQueryChannel ParseChannel(string? value) =>
        AutomationMcpErrors.ParseName<CaseQueryChannel>(
            value,
            "open needs channel, one of: " + string.Join(", ", Enum.GetNames<CaseQueryChannel>()) + ".");

    internal static (CaseQueryCategoryType CategoryType, CaseQueryCategory? Category) ParseCategory(
        string? categoryType,
        string? category)
    {
        var parsedType = AutomationMcpErrors.ParseName<CaseQueryCategoryType>(
            categoryType,
            "categoryType is required, one of: " + string.Join(", ", Enum.GetNames<CaseQueryCategoryType>()) + ".");
        CaseQueryCategory? parsedCategory = null;
        if (!string.IsNullOrWhiteSpace(category))
        {
            parsedCategory = AutomationMcpErrors.ParseName<CaseQueryCategory>(
                category,
                "category must be one of: " + string.Join(", ", Enum.GetNames<CaseQueryCategory>()) + ".");
        }

        CaseQueryRules.ValidateCategory(parsedType, parsedCategory);
        return (parsedType, parsedCategory);
    }
}
