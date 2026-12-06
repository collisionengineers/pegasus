using Microsoft.EntityFrameworkCore;
using Pegasus.Core.ImageIntake;

namespace Pegasus.Infrastructure.Persistence;

public sealed class EfDashboardPhotoLabelLookup(IDbContextFactory<PegasusDbContext> factory) : IDashboardPhotoLabelLookup
{
    public async Task<bool> IsDashboardCaptureAsync(Guid assetId, CancellationToken cancellationToken)
    {
        await using var context = await factory.CreateDbContextAsync(cancellationToken);
        return await context.PhotoCaptureItems.AsNoTracking().AnyAsync(
            item => item.IntakeAssetId == assetId && item.Kind == "dashboard", cancellationToken);
    }
}
