using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

internal static class WorkflowProfileTestData
{
    /// <summary>Change the requirements on the three starting profiles. Leave custom profiles alone.</summary>
    public static async Task ChangeStartingProfilesAsync(PegasusDbContext context, Action<WorkflowProfileEntity> change)
    {
        var profiles = await context.WorkflowProfiles.Where(item =>
            item.Id == WorkflowProfile.DefaultId || item.Name == "PCH" || item.Name == "QDOS").ToListAsync();
        foreach (var profile in profiles)
        {
            change(profile);
            profile.Version++;
        }

        await context.SaveChangesAsync();
    }

    /// <summary>Requires none of the nine items, so nothing but storage or an External estimate holds a Case.</summary>
    public static void AskForNothing(WorkflowProfileEntity profile)
    {
        profile.RequireClaimantName = false;
        profile.RequireClaimNumber = false;
        profile.RequireVehicleRegistration = false;
        profile.RequireVehicleMake = false;
        profile.RequireVehicleModel = false;
        profile.RequireVehicleMileage = false;
        profile.RequireIncidentDate = false;
        profile.RequireInspectionAddress = false;
        profile.RequireImages = false;
    }
}
