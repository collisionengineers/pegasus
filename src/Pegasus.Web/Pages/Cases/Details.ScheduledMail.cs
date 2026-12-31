using Microsoft.AspNetCore.Mvc;
using Pegasus.Core.Operations;
using Pegasus.Core.Identity;
using Pegasus.Web.Presentation;

namespace Pegasus.Web.Pages.Cases;

public sealed partial class DetailsModel
{
    public async Task<IActionResult> OnPostCheckScheduledSentAsync(Guid id, Guid scheduleId, long version,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor)) return Forbid();
        try
        {
            if (!await PostService<ScheduleMail>().RequestCheckAsync(actor, id, scheduleId, version, cancellationToken))
                TempData["CaseError"] = "The scheduled e-mail has changed.";
        }
        catch (StaffAuthorizationException) { return Forbid(); }
        return RedirectToPage("/Cases/Details", null, new { id, section = "files" }, "case-files-correspondence");
    }

    public async Task<IActionResult> OnPostScheduledMailAsync(Guid id, Guid scheduleId, long version,
        string? change, string? sendAt, CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
            return Forbid();
        if (change is not ("cancel" or "reschedule"))
            return BadRequest();

        try
        {
            if (!await PostService<ScheduleMail>().ChangeAsync(actor, id, scheduleId, version,
                    change == "cancel", sendAt, cancellationToken))
                TempData["CaseError"] = "The scheduled e-mail has changed.";
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
        catch (ArgumentException error)
        {
            TempData["CaseError"] = RefusalText.WithoutParameterTail(error);
        }
        return RedirectToPage("/Cases/Details", null, new { id, section = "files" }, "case-files-correspondence");
    }
}
