using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

internal static class WorkflowProfileTestData
{
    /// <summary>The Default profile, which every seeded Principal uses, saved as a new version of itself.</summary>
    public static async Task ChangeDefaultAsync(PegasusDbContext context, Action<WorkflowProfileEntity> change)
    {
        var profile = await context.WorkflowProfiles.SingleAsync(item => item.Id == WorkflowProfile.DefaultId);
        change(profile);
        profile.Version++;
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
