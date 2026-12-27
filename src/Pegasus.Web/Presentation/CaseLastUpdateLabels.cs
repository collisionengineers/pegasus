using System.Globalization;
using Pegasus.Core;
using Pegasus.Core.Cases;
using Pegasus.Core.Workflow;

namespace Pegasus.Web.Presentation;

/// <summary>The Cases list's stage and note words, independent of History.</summary>
public static class CaseLastUpdateLabels
{
    public readonly record struct Update(string Text, DateTimeOffset AtUtc);

    public static Update? Select(
        CaseLifecycleState? state, DateTimeOffset? createdAtUtc,
        DateTimeOffset? enteredAtUtc, CaseLastUpdate? action)
    {
        var date = CaseLastUpdateDate.Select(action?.OccurredAtUtc, action?.EventType,
            action?.Reason is not null, enteredAtUtc, createdAtUtc);
        if (action is not null && action.OccurredAtUtc == date
            && (enteredAtUtc is not { } enteredAt || action.OccurredAtUtc >= enteredAt))
        {
            var words = EventWords(action.EventType, action.Reason);
            if (words is not null)
            {
                return new(words, action.OccurredAtUtc);
            }
        }
        if (enteredAtUtc is not { } entered)
        {
            return createdAtUtc is { } created ? new("Created", created) : null;
        }
        if (state is not { } current)
        {
            return null;
        }
        if (createdAtUtc == entered)
        {
            return new("Created", entered);
        }
        var label = current switch
        {
            CaseLifecycleState.NotReady => "Moved to Not ready",
            CaseLifecycleState.Review => "Moved to Review",
            CaseLifecycleState.ReportPreparation => "Moved to With Engineer",
            CaseLifecycleState.Held => "On hold",
            CaseLifecycleState.ReportSent => "Report sent",
            CaseLifecycleState.PrincipalCancelled or CaseLifecycleState.CollisionEngineersRejected
                or CaseLifecycleState.CreatedInError or CaseLifecycleState.SourceEmailUnlinked => "Closed",
            _ => null
        };
        return label is null ? null : new(label, entered);
    }

    private static string? EventWords(string type, string? reason) => type switch
    {
        "operator_note" => reason,
        "manual_case_created" or "case_created_as_replacement" => "Created",
        "case_held" => "On hold",
        "case_hold_released" => "Hold released",
        "case_returned_to_review" => "Returned to Review",
        "case_returned_to_engineer" => "Returned to engineer",
        "case_reopened_NotReady" or "case_reopened_Review" or "case_reopened_ReportPreparation"
            or "case_reopened_ReportSent" => "Reopened",
        "garage_authorised" => "Garage authorised",
        "garage_estimate_completed_requirements" => "Moved to Review",
        "case_closed_PrincipalCancelled" or "case_closed_CollisionEngineersRejected"
            or "case_created_in_error_replaced" => "Closed",
        "state_ReportPreparation" when reason == "Set to Unassigned" => "Unassigned",
        "state_ReportPreparation" when reason?.StartsWith("Assigned to ", StringComparison.Ordinal) == true => reason,
        "state_ReportPreparation" when reason?.StartsWith("Taken by ", StringComparison.Ordinal) == true =>
            "Assigned to " + reason!["Taken by ".Length..],
        _ => null
    };

    public static string Date(DateTimeOffset atUtc, DateTimeOffset nowUtc)
    {
        var date = LondonCalendar.DateAt(atUtc);
        var format = date.Year == LondonCalendar.DateAt(nowUtc).Year ? "d MMM" : "d MMM yyyy";
        return date.ToString(format, CultureInfo.InvariantCulture);
    }
}
