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
    [McpServerTool(
        Name = "pegasus_report_artifact_download",
        Title = "Open generated report document",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false)]
    [Description("Open a generated report document using the generation and document IDs from pegasus_report_list. A stored document can carry contentUrl; one being stored returns its filing state without original bytes.")]
    public Task<CallToolResult> DownloadAsync(
        [Description(AutomationToolText.CaseId)] Guid caseId,
        [Description("The generationId from pegasus_report_list.")] Guid generationId,
        [Description("The artifactId from pegasus_report_list.")] Guid artifactId,
        [Description(AutomationCaseWork.WorkDescription)] string? work = null,
        [Description("Byte budget for inline content; 0 selects 100 KiB, at most 10 MiB.")] int maxInlineBytes = 0,
        [Description("For a PDF, the first page to return (1-based); omit to start at page 1.")] int? fromPage = null,
        CancellationToken cancellationToken = default) =>
        auditor.CallAsync("pegasus_report_artifact_download", AutomationMcpAuditor.Resource(caseId), async context =>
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
            var occurrence = artifact.VersionId is { } versionId
                ? CaseFiles.Live(await documents.ListAsync(caseId, cancellationToken))
                    .FirstOrDefault(file => file.Version.Id == versionId && file.Occurrence.DocumentId == artifact.DocumentId)?.Occurrence
                : null;
            var url = occurrence is not null && artifact.VersionId is { } confirmedVersion
                ? $"/automation/documents/{occurrence.Id:D}/versions/{confirmedVersion:D}?caseId={caseId:D}"
                : null;
            if (url is null)
                return AutomationFileContent.ToResult([], new ReportArtifactDownloadToolResult(caseId, workName, generationId,
                    artifactId, artifact.Filing.ToString(), artifact.FileName, artifact.MediaType, artifact.ContentLength,
                    artifact.Sha256, false, null, null, context.TraceIdentifier));
            await using var content = await artifacts.OpenAsync(context.Actor, caseId, generationId, artifactId, cancellationToken);
            if (fromPage is not null && !AutomationFileContent.IsPdf(content.MediaType))
                throw new McpException("fromPage is only valid for a PDF.");
            AutomationFileDelivery delivery;
            if (AutomationFileContent.CanDeliverInline(content.MediaType, content.ContentLength, limit))
            {
                using var buffer = new MemoryStream();
                await content.Content.CopyToAsync(buffer, cancellationToken);
                delivery = await AutomationFileContent.DeliverAsync(images, pdfText, content.FileName, content.MediaType,
                    content.ContentLength, content.Sha256, buffer.ToArray(), limit, url, cancellationToken, fromPage,
                    renderScannedPages: true);
            }
            else
            {
                delivery = AutomationFileContent.Withheld(content.FileName, content.MediaType, content.ContentLength,
                    content.Sha256, AutomationFileContent.InlineLimitNotice(content.ContentLength, content.MediaType, limit), url);
            }
            return AutomationFileContent.ToResult(delivery, new ReportArtifactDownloadToolResult(caseId, workName, generationId,
                artifactId, artifact.Filing.ToString(), content.FileName, content.MediaType, content.ContentLength, content.Sha256,
                delivery.ContentIncluded, url, delivery.Notice, context.TraceIdentifier));
        }, cancellationToken);
}
