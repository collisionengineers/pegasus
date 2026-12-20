using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Reports;
using Pegasus.Infrastructure.Custody;

namespace Pegasus.Infrastructure.Reports;

internal sealed class ReportPrintPictureKeeper(IReadLogicalDocumentVersion reader) : IKeepReportPrintPicture
{
    public async Task<ReportPrintPictureOutcome> KeepAsync(
        ActionActor actor, ReportPrintPictureCandidate candidate, CancellationToken cancellationToken)
    {
        if (!ReportImageEvidence.IsAcceptedContentType(candidate.MediaType)) return ReportPrintPictureOutcome.Unprintable;
        var reads = await reader.PrepareAsync(actor, candidate.CaseId,
            [new(candidate.DocumentId, candidate.VersionId, candidate.Sha256, candidate.ContentLength)], cancellationToken);
        var read = reads[0];
        var copies = read.DerivedCopies;
        if (copies is null) return ReportPrintPictureOutcome.Unprintable;
        float? height = candidate.Slot ? ReportChrome.LeadSlotHeight : null;
        var variant = ReportPhotoPreparation.KeptVariant(candidate.Sha256, candidate.Rotation, candidate.Crop, height);
        if (await copies.ReadAsync(variant, cancellationToken) is not null) return ReportPrintPictureOutcome.AlreadyKept;
        await using var content = await read.OpenAsync(cancellationToken);
        using var buffer = new MemoryStream();
        await content.Content.CopyToAsync(buffer, cancellationToken);
        var picture = ReportPhotoPreparation.Prepare(buffer.ToArray(), candidate.VersionId.ToString("D"),
            candidate.Rotation, candidate.Crop, height, cancellationToken);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(CachedDocumentContentStore.FilingPublishTimeout);
        await copies.KeepAsync(variant, picture, bounded.Token);
        return ReportPrintPictureOutcome.Made;
    }
}
