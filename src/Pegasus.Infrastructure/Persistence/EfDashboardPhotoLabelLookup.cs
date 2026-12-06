using Microsoft.EntityFrameworkCore;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.PhotoCapture;

namespace Pegasus.Infrastructure.Persistence;

public sealed class EfDashboardPhotoLabelLookup(IDbContextFactory<PegasusDbContext> factory) : IDashboardPhotoLabelLookup
{
    public async Task<string?> FindPrincipalCodeAsync(IntakeReceipt receipt, CancellationToken cancellationToken)
    {
        var caseId = receipt.CurrentCaseId ?? receipt.DeclaredCaseId;
        if (caseId is null) return receipt.InstructionDraft?.SuggestedPrincipalCode;
        await using var context = await factory.CreateDbContextAsync(cancellationToken);
        return await context.Cases.AsNoTracking().Where(item => item.Id == caseId)
            .Select(item => item.Principal.Code).SingleOrDefaultAsync(cancellationToken)
            ?? receipt.InstructionDraft?.SuggestedPrincipalCode;
    }

    public async Task<bool> IsDashboardCaptureAsync(IntakeReceipt receipt, Guid assetId, CancellationToken cancellationToken)
    {
        await using var context = await factory.CreateDbContextAsync(cancellationToken);
        return await IsDashboardCaptureAsync(context, assetId,
            receipt.SourceIdentity.Channel == IntakeSourceChannel.PhotoCapture,
            receipt.SourceIdentity.ExternalReceiptToken, cancellationToken);
    }

    internal static async Task<bool> IsDashboardCaptureAsync(PegasusDbContext context, Guid assetId,
        bool isPhotoCapture, string receiptToken, CancellationToken cancellationToken)
    {
        if (await context.PhotoCaptureItems.AsNoTracking().AnyAsync(
            item => item.IntakeAssetId == assetId && item.Kind == "dashboard", cancellationToken)) return true;
        if (!isPhotoCapture
            || !PhotoCaptureIntakeRules.TryReadMemberToken(receiptToken, out var captureId, out var batch, out var ordinal)) return false;
        return await context.PhotoCaptureItems.AsNoTracking().AnyAsync(
            item => item.CaptureId == captureId && item.Batch == batch && item.Ordinal == ordinal && item.Kind == "dashboard", cancellationToken);
    }
}
