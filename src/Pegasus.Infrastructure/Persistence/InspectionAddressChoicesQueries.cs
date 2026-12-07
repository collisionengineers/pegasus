using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Address;
using Pegasus.Core.Cases;
using Pegasus.Core.ImageIntake;

namespace Pegasus.Infrastructure.Persistence;

public sealed class InspectionAddressChoicesQueries(
    IDbContextFactory<PegasusDbContext> contextFactory)
    : IInspectionAddressChoicesQueries
{
    public async Task<IReadOnlyList<string>> GetPreviousAddressesAsync(
        Guid caseId,
        CancellationToken cancellationToken)
    {
        if (caseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(caseId));
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var principalIds = context.Cases.Where(item => item.Id == caseId).Select(item => item.PrincipalId);
        var confirmed = await context.CaseDataFields.AsNoTracking()
            .Where(field => field.FieldName == CaseDataFieldNames.InspectionAddress
                && field.ValueKind == CaseDataCodes.Confirmed
                && field.ConfirmedAtUtc != null
                && field.Snapshot.Work.Kind == CaseWorkKinds.Primary
                && field.Snapshot.Work.CaseId != caseId
                && principalIds.Contains(field.Snapshot.Work.Case.PrincipalId)
                && field.Value != Ext18InspectionAddressPolicy.ImageBasedAssessment)
            .Select(field => new
            {
                field.Value,
                ConfirmedAtUtc = field.ConfirmedAtUtc!.Value
            })
            .ToListAsync(cancellationToken);

        // One entry per address, ignoring case and outer spaces, ordered by its
        // most recent confirmation.
        return confirmed
            .Where(candidate => !string.IsNullOrWhiteSpace(candidate.Value))
            .GroupBy(candidate => candidate.Value.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(candidate => candidate.ConfirmedAtUtc).First())
            .OrderByDescending(candidate => candidate.ConfirmedAtUtc)
            .Select(candidate => candidate.Value.Trim())
            .ToArray();
    }

    public async Task<IReadOnlyList<DirectoryInspectionLocation>> GetDirectoryLocationsAsync(
        Guid caseId,
        CancellationToken cancellationToken)
    {
        if (caseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(caseId));
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var principalIds = context.Cases.Where(item => item.Id == caseId).Select(item => item.PrincipalId);
        return await context.InspectionLocations.AsNoTracking()
            .Where(location => location.Active
                && location.PrincipalLinks.Any(link => principalIds.Contains(link.PrincipalId)))
            .OrderBy(location => location.Name)
            .ThenBy(location => location.Id)
            .Select(location => new DirectoryInspectionLocation(location.Id, location.Name, location.Address))
            .ToArrayAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ImageSourceInspectionAddress>> GetImageSourceAddressesAsync(
        Guid caseId,
        CancellationToken cancellationToken)
    {
        if (caseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(caseId));
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var mergedState = EfImageIntakeStore.ToCode(ImageInitiatedCaseState.MergedIntoInstructionCase);
        var merged = await context.ImageIntakes.AsNoTracking()
            .Where(item => item.LifecycleState == mergedState && item.MergedIntoCaseId == caseId)
            .Select(item => new { item.OriginReceiptId, item.SubmissionGroupId })
            .ToListAsync(cancellationToken);
        if (merged.Count == 0)
        {
            return [];
        }

        var groupIds = merged
            .Where(item => item.SubmissionGroupId is not null)
            .Select(item => item.SubmissionGroupId!.Value)
            .Distinct()
            .ToArray();
        var groupMembers = await EfImageIntakeStore.ResolveGroupMemberReceiptsAsync(
            context,
            groupIds,
            registeredOnly: true,
            cancellationToken);
        var receiptIds = merged
            .Select(item => item.OriginReceiptId)
            .Concat(groupMembers.Values.SelectMany(members => members.Select(member => member.ProcessedReceiptId)))
            .Distinct()
            .ToArray();
        var whatsAppReceipts = await context.IntakeReceipts.AsNoTracking()
            .Where(receipt => receiptIds.Contains(receipt.Id) && receipt.SourceChannel == "whatsapp")
            .Select(receipt => new { receipt.Id, receipt.ExternalReceiptToken })
            .ToListAsync(cancellationToken);
        if (whatsAppReceipts.Count == 0)
        {
            return [];
        }

        return await EfImageIntakeSourceReads.ReadConfirmedAddressesForMergedReceiptsAsync(
            context,
            whatsAppReceipts.Select(receipt => receipt.Id).ToArray(),
            whatsAppReceipts.Select(receipt => receipt.ExternalReceiptToken).ToArray(),
            cancellationToken);
    }
}
