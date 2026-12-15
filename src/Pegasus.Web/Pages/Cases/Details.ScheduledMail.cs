using Microsoft.AspNetCore.Mvc;
using Pegasus.Core.Operations;
using Pegasus.Core.Identity;

namespace Pegasus.Web.Pages.Cases;

public sealed partial class DetailsModel
{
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
                TempData["CaseError"] = "The scheduled email has changed.";
        }
        catch (Exception error) when (error is UnauthorizedAccessException or StaffAuthorizationException)
        {
            return Forbid();
        }
        catch (ArgumentException error)
        {
            TempData["CaseError"] = error.Message;
        }
        return RedirectToPage("/Cases/Details", null, new { id, section = "files" }, "case-files-correspondence");
    }
}
