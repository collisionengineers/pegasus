using System.Security.Cryptography;
using Pegasus.Core.Reports;
using Pegasus.Core.Documents;
using QuestPDF.Fluent;

namespace Pegasus.Infrastructure.Reports;

internal sealed class QuestPdfEstimateDocumentRenderer(ReportRenderGate gate) : IEstimateDocumentRenderer
{
    private const string GarageFiguresFileSuffix = "garage_figures.pdf";
    private const int MaximumPages = 20;
    private const int MaximumPdfBytes = 10 * 1024 * 1024;
    private readonly ReportRenderGate gate = gate ?? throw new ArgumentNullException(nameof(gate));

    public string EngineVersion { get; } =
        $"QuestPDF/{typeof(QuestPDF.Settings).Assembly.GetName().Version}";

    public async Task<RenderedReportArtifact> RenderAsync(
        EstimateDocumentSnapshot snapshot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        snapshot.Validate();
        ReportResources.RegisterFonts();
        var pageCount = new PageCountProbe();
        var pdf = await gate.RunAsync(
            _ =>
            {
                using var timing = DocumentReadTelemetry.StartReportPhase("report.estimate.render");
                try { return Task.FromResult(EstimateDocumentLayout.Compose(snapshot, pageCount).GeneratePdf()); }
                catch { timing?.SetStatus(System.Diagnostics.ActivityStatusCode.Error); throw; }
            },
            cancellationToken).ConfigureAwait(false);
        if (pdf.Length > MaximumPdfBytes)
        {
            throw new ReportRenderRejectedException("The estimate document is too large to return.");
        }
        var pages = pageCount.Count;
        if (pages > MaximumPages)
        {
            throw new ReportRenderRejectedException("The estimate document has too many pages to return.");
        }
        var parts = new[]
        {
            ReportChrome.Slug(snapshot.OurReference),
            ReportChrome.Slug(snapshot.EstimateName),
            "estimate.pdf",
        };
        var fileName = string.Join('_', parts);
        if (fileName.Length > 120)
        {
            fileName = fileName[..116] + ".pdf";
        }
        return new(
            fileName,
            pdf,
            pages,
            Convert.ToHexStringLower(SHA256.HashData(pdf)),
            EstimateDocumentContract.TemplateVersion,
            EngineVersion);
    }

    public async Task<RenderedReportArtifact> RenderAsync(
        GarageFiguresSnapshot snapshot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ReportResources.RegisterFonts();
        var pageCount = new PageCountProbe();
        var pdf = await gate.RunAsync(
            _ => Task.FromResult(GarageFiguresLayout.Compose(snapshot, pageCount).GeneratePdf()),
            cancellationToken).ConfigureAwait(false);
        if (pdf.Length > MaximumPdfBytes || pageCount.Count > MaximumPages)
        {
            throw new ReportRenderRejectedException(GarageFiguresSnapshot.NotGenerated);
        }
        return new(
            $"{ReportChrome.Slug(snapshot.Report.OurReference)}_{GarageFiguresFileSuffix}",
            pdf,
            pageCount.Count,
            Convert.ToHexStringLower(SHA256.HashData(pdf)),
            GarageFiguresSnapshot.TemplateVersion,
            EngineVersion);
    }
}
