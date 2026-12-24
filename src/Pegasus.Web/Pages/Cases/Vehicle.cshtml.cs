using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Pegasus.Core.Identity;
using Pegasus.Core.Vehicle;
using Pegasus.Core.Workflow;

namespace Pegasus.Web.Pages.Cases;

/// <summary>
/// The Case workspace's vehicle actions: one DVLA/DVSA lookup, asked at once
/// and answered in a dialog; Use selected, which writes the ticked values of
/// that answer; and Run Experian check, whose answer replaces the Vehicle
/// history text. Each redirects back to the Vehicle section.
/// The lookup is an immediate post inside the edit session (v25 decision F):
/// it checks the kept mileage figures again, and the session goes on with the
/// lease the press hands back.
/// </summary>
[Authorize(
    Roles = StaffRoleNames.Administrator + "," + StaffRoleNames.Engineer + "," + StaffRoleNames.User)]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public sealed class VehicleModel(
    PressVehicleLookup pressVehicleLookup,
    ApplyVehicleLookupPicks applyVehicleLookupPicks,
    RunVehicleHistoryCheck runVehicleHistoryCheck,
    ICaseWorkflowQueries workflows,
    CaseEditLeases leases,
    ILogger<VehicleModel> logger) : CaseMutationPageModel(logger), Pegasus.Web.Presentation.IShellFreeGet
{
    protected override (ICaseWorkflowQueries Workflows, CaseEditLeases Leases)? LeaseReclaim => (workflows, leases);

    public IActionResult OnGet() => NotFound();

    public Task<IActionResult> OnPostRequestVehicleLookupAsync(
        Guid id,
        long expectedVersion,
        string operationKey,
        string editLeaseToken,
        string registration,
        CancellationToken cancellationToken)
    {
        Guid? observationId = null;
        return ExecuteCommandAsync(
            id,
            editLeaseToken,
            "press_vehicle_lookup",
            async actor =>
            {
                var press = await pressVehicleLookup.ExecuteAsync(
                    new(id, expectedVersion, registration, actor, operationKey, editLeaseToken),
                    cancellationToken);
                observationId = press.Observation.Id;
                if (press.SessionLease is { } lease)
                {
                    ContinueSession(lease.Token);
                }
                else
                {
                    // A repeated press by someone no longer editing.
                    SkipLeaseReclaim();
                }
                return null;
            },
            _ => CaseCommandRefused,
            caseId => observationId is null
                ? RedirectToVehicle(caseId)
                // The dialog is the answer: no notice says it again.
                : RedirectToPage("/Cases/Details", new
                {
                    id = caseId,
                    section = "vehicle",
                    view = ReturnView,
                    dialog = DetailsModel.VehicleLookupDialogKey,
                    observation = observationId
                }),
            keepEditing: true);
    }

    /// <summary>
    /// Use selected: the ticked values of one recorded answer go onto the
    /// Case. With nothing ticked nothing changes.
    /// </summary>
    public Task<IActionResult> OnPostUseVehicleLookupAsync(
        Guid id,
        long expectedVersion,
        string operationKey,
        string editLeaseToken,
        Guid observationId,
        VehicleLookupPick[] picks,
        CancellationToken cancellationToken) =>
        ExecuteCommandAsync(
            id,
            editLeaseToken,
            "use_vehicle_lookup",
            async actor =>
            {
                var applied = await applyVehicleLookupPicks.ExecuteAsync(
                    new(id, expectedVersion, observationId, picks, actor, operationKey, editLeaseToken),
                    cancellationToken);
                if (applied.SessionLease is { } lease)
                {
                    ContinueSession(lease.Token);
                }
                else if (applied.Version == expectedVersion)
                {
                    ContinueSession(editLeaseToken);
                }
                return null;
            },
            _ => CaseCommandRefused,
            RedirectToVehicle,
            keepEditing: true);

    private RedirectToPageResult RedirectToVehicle(Guid caseId) =>
        RedirectToPage("/Cases/Details", new { id = caseId, section = "vehicle", view = ReturnView });

    /// <summary>
    /// Run Experian check, pressed while the Vehicle history text is editable.
    /// A recorded answer needs no notice: the text is the answer. A
    /// vehicle Experian does not hold says so, and a check that could not
    /// answer says it is unavailable; neither changes the text.
    /// </summary>
    public Task<IActionResult> OnPostRunExperianCheckAsync(
        Guid id,
        long expectedVersion,
        string operationKey,
        string editLeaseToken,
        string registration,
        CancellationToken cancellationToken) =>
        ExecuteCaseCommandUnderLeaseAsync(
            id,
            expectedVersion,
            editLeaseToken,
            "run_experian_check",
            async (actor, lease) =>
                await runVehicleHistoryCheck.ExecuteAsync(
                    new(id, expectedVersion, actor, operationKey, lease, registration),
                    cancellationToken) == VehicleHistoryCheckOutcome.NotFound
                    ? Pegasus.Web.Presentation.CaseWorkspaceLabels.Vehicle.ExperianNoVehicleData
                    : null,
            exception => exception is VehicleHistoryCheckUnavailableException
                ? Pegasus.Web.Presentation.CaseWorkspaceLabels.Vehicle.ExperianCheckUnavailable
                : exception is StaleVehicleAnswerException
                    ? Pegasus.Web.Presentation.CaseWorkspaceLabels.GlassSession.CaseChanged
                : CaseCommandRefused,
            RedirectToVehicle);
}
