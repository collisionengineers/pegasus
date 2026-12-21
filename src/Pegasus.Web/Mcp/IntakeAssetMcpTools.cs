using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Pegasus.Core.Documents;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;

namespace Pegasus.Web.Mcp;

/// <summary>
/// One retained file of a receipt as <c>pegasus_received_file_download</c>
/// hands it back: the file's identity, whether its content came inline, whether
/// that content is the photograph's prepared preview, and where the original
/// bytes are.
/// </summary>
internal sealed record ReceivedFileToolResult(
    Guid ReceiptId,
    Guid? AssetId,
    [property: Description("True only when an image block that is the photograph's prepared preview, drawn with its crop and rotation, was delivered; false for an original, and when nothing came inline.")] bool Preview,
    [property: Description("The version that names the preview drawn: the recorded preparation version while a crop or rotation is on the photograph, 0 when it draws the whole frame, whether never prepared or cleared; 0 for an original and when nothing came inline.")] long TileVersion,
    string FileName,
    string MediaType,
    long ContentLength,
    string Sha256,
    bool ContentIncluded,
    string ContentUrl,
    string? Notice,
    string CorrelationId);

/// <summary>
/// A received file for the Automation Actor under <c>automation.intake</c>,
/// delivered as the other download tools deliver one
/// (<see cref="AutomationFileContent"/>): the receipt's own source, one
/// retained file or photograph of a receipt, or a photograph's prepared
/// preview. The receipt's source takes the Unidentified and Triage source
/// download's own path; a single file adds the third original-bytes route.
/// </summary>
[McpServerToolType]
internal sealed class IntakeAssetMcpTools(
    GetIntakeSourceMetadata getSourceMetadata,
    IDownloadIntakeSource downloadSource,
    IIntakeReceiptQueries receipts,
    IDownloadIntakeAsset downloadAsset,
    ReadPreCaseImageThumbnail readPreCaseThumbnail,
    IRenderImageForDelivery images,
    IExtractPdfPageText pdfText,
    AutomationMcpAuditor auditor)
{
    private const string NotFoundRefusal = "The retained file was not found.";

    private const string PreviewNeedsAssetRefusal = "preview takes assetId.";

    private const string PreviewNeedsPhotographRefusal = "preview is for a photograph; the retained file is not an image.";

    [McpServerTool(
        Name = "pegasus_received_file_download",
        Title = "Open a received file, photograph or its prepared preview",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false)]
    [Description("Opens a received file as native content, by its receipt and file identifiers: the receipt's own source by receiptId alone; one retained file or photograph of that receipt by assetId; or, with the assetId of a photograph and preview true, the photograph's prepared preview, drawn with its crop and rotation as its record shows it. A photograph that did not render is served whole as its original, so preview in the result says which came. An image comes as a JPEG image block, a PDF as its page text and a small text file as its text, within maxInlineBytes; anything else, or over 10 MiB, as metadata only. Every result carries the file name, media type, size, SHA-256 and an authenticated contentUrl for the original bytes, which takes the same bearer token and the Intake scope. assetId is files[].assetId from pegasus_intake_get, images[].intakeAssetId from pegasus_pre_case_image_get, or images[].assetId from pegasus_image_intake_get, which an image with no retained asset lacks.")]
    public async Task<CallToolResult> DownloadAsync(
        [Description("The receipt's identifier.")] Guid receiptId,
        [Description("One retained file or photograph of that receipt; omit for the receipt's own source.")] Guid? assetId = null,
        [Description("With the assetId of a photograph: true asks for its prepared preview in place of the original; read preview in the result to know which came.")] bool preview = false,
        [Description("Byte budget for inline content; 0 selects 100 KiB, at most 10 MiB.")] int maxInlineBytes = 0,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_received_file_download",
            AutomationMcpAuditor.Resource(receiptId),
            async context =>
            {
                var id = AutomationMcpErrors.RequireId(receiptId, "receipt identifier");
                if (assetId is not { } file)
                {
                    // A preview is of one photograph: it never falls back to
                    // the receipt's source.
                    if (preview)
                    {
                        throw new McpException(PreviewNeedsAssetRefusal);
                    }

                    // The receipt's own source, by the path the Unidentified and
                    // Triage source downloads take.
                    return await IntakeSourceMcpContent.DownloadAsync(
                        getSourceMetadata,
                        downloadSource,
                        images,
                        pdfText,
                        id,
                        context.Actor,
                        maxInlineBytes,
                        context.TraceIdentifier,
                        cancellationToken);
                }

                var inlineLimit = AutomationFileContent.NormalizeInlineLimit(maxInlineBytes);
                // The file's recorded identity is read under the receipt named,
                // and found to be its, before any byte is.
                var asset = await receipts.GetAssetAsync(id, file, cancellationToken)
                    ?? throw new McpException(NotFoundRefusal);
                if (preview && !AutomationFileContent.IsImage(asset.MediaType))
                {
                    throw new McpException(PreviewNeedsPhotographRefusal);
                }

                var contentUrl = AssetContentUrl(id, file);
                // The ten-megabyte custody bound and the caller's budget are
                // decided on the recorded identity, so no byte is read for a
                // file that can only be metadata, preview or original.
                if (!AutomationFileContent.CanDeliverInline(asset.MediaType, asset.ContentLength, inlineLimit))
                {
                    var notice = AutomationFileContent.InlineLimitNotice(asset.ContentLength, asset.MediaType, inlineLimit);
                    return AutomationFileContent.ToResult(
                        AutomationFileContent.Withheld(asset.FileName, asset.MediaType, asset.ContentLength, asset.ContentHash, notice, contentUrl),
                        ResultOf(id, asset, false, 0, false, notice, contentUrl, context.TraceIdentifier));
                }

                if (preview)
                {
                    await using var read = await readPreCaseThumbnail.OpenAsync(
                        new PreCaseImageThumbnailQuery(id, file, context.Actor), cancellationToken);
                    // The preview is a rendering of the photograph, so the summary
                    // and the content URL stay the photograph's own. A photograph
                    // that did not render is served whole, as the record's tile is,
                    // from the original that read already verified.
                    if (read.Tile is { } tile)
                    {
                        var buffer = new byte[checked((int)tile.Rendering.ContentLength)];
                        await tile.Rendering.Content.ReadExactlyAsync(buffer, cancellationToken);
                        return await DeliverAsync(id, buffer, asset, tile.PreparationVersion, inlineLimit, contentUrl, context.TraceIdentifier, cancellationToken);
                    }

                    if (read.Original is { } verified)
                    {
                        return await DeliverAsync(id, verified.Content, asset, null, inlineLimit, contentUrl, context.TraceIdentifier, cancellationToken);
                    }
                }

                var download = await downloadAsset.ExecuteAsync(
                    new DownloadIntakeAssetQuery(id, file, context.Actor, AutomationMcpErrors.MaximumDocumentBytes),
                    cancellationToken)
                    ?? throw new McpException(NotFoundRefusal);
                return await DeliverAsync(id, download.Content, asset, null, inlineLimit, contentUrl, context.TraceIdentifier, cancellationToken);
            },
            cancellationToken);
    }

    /// <summary>Where the original bytes of one retained file of a receipt are.</summary>
    internal static string AssetContentUrl(Guid receiptId, Guid assetId) =>
        $"{AutomationMcp.IntakeAssetContentPath}/{receiptId:D}/{assetId:D}";

    /// <summary>
    /// The file's content as the other download tools deliver it. A preview is
    /// said to have come only when its block did: withheld content leaves
    /// <c>preview</c> false and <c>tileVersion</c> 0, whatever was asked.
    /// </summary>
    private async Task<CallToolResult> DeliverAsync(
        Guid receiptId,
        ReadOnlyMemory<byte> content,
        IntakeAssetRecord asset,
        long? tileVersion,
        int inlineLimit,
        string contentUrl,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var delivery = await AutomationFileContent.DeliverAsync(
            images,
            pdfText,
            asset.FileName,
            asset.MediaType,
            asset.ContentLength,
            asset.ContentHash,
            content,
            inlineLimit,
            contentUrl,
            cancellationToken);
        var previewDelivered = tileVersion is not null && delivery.ContentIncluded;
        return AutomationFileContent.ToResult(
            delivery,
            ResultOf(
                receiptId,
                asset,
                previewDelivered,
                previewDelivered ? tileVersion!.Value : 0,
                delivery.ContentIncluded,
                delivery.Notice,
                contentUrl,
                correlationId));
    }

    private static ReceivedFileToolResult ResultOf(
        Guid receiptId,
        IntakeAssetRecord asset,
        bool preview,
        long tileVersion,
        bool contentIncluded,
        string? notice,
        string contentUrl,
        string correlationId) => new(
        receiptId,
        asset.Id,
        preview,
        tileVersion,
        asset.FileName,
        asset.MediaType,
        asset.ContentLength,
        asset.ContentHash,
        contentIncluded,
        contentUrl,
        notice,
        correlationId);
}
