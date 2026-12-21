using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Reports;

namespace Pegasus.Web.Mcp;

internal sealed record ReportArtifactDownloadToolResult(
    Guid CaseId,
    string Work,
    Guid GenerationId,
    Guid ArtifactId,
    string Filing,
    string? FileName,
    string? MediaType,
    long? ContentLength,
    string? Sha256,
    bool ContentIncluded,
    string? ContentUrl,
    string? Notice,
    string CorrelationId);

[McpServerToolType]
internal sealed class ReportArtifactMcpTools(
    IGetCaseHeader getCaseHeader,
    CaseReportActs reportActs,
    ICaseReportGenerationStore reportGenerations,
    IGeneratedCaseArtifactStore artifacts,
    ICaseDocumentQueries documents,
    IRenderImageForDelivery images,
    IExtractPdfPageText pdfText,
    AutomationMcpAuditor auditor)
{
    private const string NoUrlStep = "Open it on the Case page.";

    [McpServerTool(
        Name = "pegasus_report_artifact_download",
        Title = "Open generated report document",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false)]
    [Description("Open report: open a generated report document using generationId and artifactId from pegasus_report_list. A PDF returns complete text pages and scanned pages as image blocks.")]
    public Task<CallToolResult> DownloadAsync(
        [Description(AutomationToolText.CaseId)] Guid caseId,
        [Description("The generationId from pegasus_report_list.")] Guid generationId,
        [Description("The artifactId from pegasus_report_list.")] Guid artifactId,
        [Description(AutomationCaseWork.WorkDescription)] string? work = null,
        [Description("Byte budget for inline content; 0 selects 100 KiB, at most 10 MiB.")] int maxInlineBytes = 0,
        [Description("For a PDF only, the first page to return (1-based); omit to start at page 1.")] int? fromPage = null,
        CancellationToken cancellationToken = default)
    {
        return auditor.CallAsync("pegasus_report_artifact_download", AutomationMcpAuditor.Resource(caseId), async context =>
        {
            AutomationMcpErrors.RequireId(caseId, "case identifier");
            AutomationMcpErrors.RequireId(generationId, "generation identifier");
            AutomationMcpErrors.RequireId(artifactId, "artifact identifier");
            var limit = AutomationFileContent.NormalizeInlineLimit(maxInlineBytes);
            if (fromPage is < 1) throw new McpException("fromPage must be 1 or greater.");
            var (selector, workName) = await AutomationCaseWork.ReadWorkAsync(getCaseHeader, caseId, context.Actor, work, cancellationToken);
            if (await reportActs.GetAccessAsync(context.Actor, caseId, cancellationToken) == CaseReportActAccess.NotOpen)
                throw new McpException("The case was not found.");
            var generation = (await reportGenerations.ListAsync(context.Actor, caseId, selector, cancellationToken))
                .FirstOrDefault(item => item.Id == generationId)
                ?? throw new McpException("The generation is not a report generation of this work.");
            var artifact = generation.Artifacts.FirstOrDefault(item => item.Id == artifactId)
                ?? throw new McpException("The generated artifact is unavailable.");
            var file = artifact.VersionId is { } versionId
                ? CaseFiles.Live(await documents.ListAsync(caseId, cancellationToken))
                    .FirstOrDefault(item => item.Version.Id == versionId && item.Occurrence.DocumentId == artifact.DocumentId)
                : null;
            var url = file is not null
                ? DocumentMcpTools.ContentUrl(caseId, file.Occurrence.Id, file.Version.Id)
                : null;
            var fileName = file?.Version.FileName ?? artifact.FileName;
            var mediaType = file?.Version.MediaType ?? artifact.MediaType;
            var length = file?.Version.ContentLength ?? artifact.ContentLength;
            var sha256 = file?.Version.Sha256 ?? artifact.Sha256;
            ReportArtifactDownloadToolResult Metadata(bool included, string? notice) => new(caseId, workName, generationId,
                artifactId, artifact.Filing.ToString(), fileName, mediaType, length, sha256, included, url, notice, context.TraceIdentifier);
            if (mediaType is not null && fromPage is not null && !AutomationFileContent.IsPdf(mediaType))
                throw new McpException("fromPage is only valid for a PDF.");
            if (fileName is null || mediaType is null || length is null || sha256 is null
                || (url is null && artifact.Filing != CaseReportArtifactFiling.BeingStored))
                return AutomationFileContent.ToResult([], Metadata(false, null));
            if (!AutomationFileContent.CanDeliverInline(mediaType, length.Value, limit))
            {
                if (url is null)
                    return AutomationFileContent.ToResult(
                        AutomationFileContent.Withheld(fileName, mediaType, length.Value, sha256, NoUrlStep, null), Metadata(false, NoUrlStep));
                var notice = AutomationFileContent.InlineLimitNotice(length.Value, mediaType, limit);
                return AutomationFileContent.ToResult(
                    AutomationFileContent.Withheld(fileName, mediaType, length.Value, sha256, notice, url), Metadata(false, notice));
            }
            await using var content = await artifacts.OpenForDeliveryAsync(context.Actor, caseId, generationId, artifactId, cancellationToken);
            using var buffer = new MemoryStream();
            await content.Content.CopyToAsync(buffer, cancellationToken);
            var delivery = url is null
                ? await AutomationFileContent.DeliverWithoutUrlIfCompleteAsync(images, pdfText, content.FileName, content.MediaType,
                    content.ContentLength, content.Sha256, buffer.ToArray(), limit, fromPage, cancellationToken)
                : await AutomationFileContent.DeliverAsync(images, pdfText, content.FileName, content.MediaType,
                    content.ContentLength, content.Sha256, buffer.ToArray(), limit, url, cancellationToken, fromPage,
                    renderScannedPages: true, requirePageContent: true);
            if (url is null && !delivery.ContentIncluded)
                return AutomationFileContent.ToResult(
                    AutomationFileContent.Withheld(fileName, mediaType, length.Value, sha256, NoUrlStep, null), Metadata(false, NoUrlStep));
            if (delivery.ContentIncluded)
                await artifacts.RecordDeliveredAsync(context.Actor, caseId, generationId, artifactId, cancellationToken);
            return AutomationFileContent.ToResult(delivery, Metadata(delivery.ContentIncluded, delivery.Notice));
        }, cancellationToken);
    }
}
