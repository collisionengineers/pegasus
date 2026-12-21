using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Pegasus.Core.Documents;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;

namespace Pegasus.Web.Mcp;

/// <summary>One photograph of a pre-Case record and what is recorded on it.</summary>
internal sealed record PreCaseImageToolItem(
    Guid ReceiptId,
    Guid IntakeAssetId,
    string FileName,
    string MediaType,
    string CustodyState,
    [property: Description("Clockwise rotation in degrees: 0, 90, 180 or 270.")] int Rotation,
    [property: Description("The recorded crop as fractions of the rotated image; null is the whole frame.")] ImageCropToolInput? Crop,
    [property: Description("The preparation version; 0 when nothing is recorded. crop and clear_crop take it.")] long PreparationVersion,
    bool IsPrepared,
    IReadOnlyList<ImageTagAssignment> Tags);

internal sealed record PreCaseImageToolDetail(
    string RecordKind,
    Guid RecordId,
    string Reference,
    string State,
    bool CanPrepare,
    IReadOnlyList<PreCaseImageToolItem> Images,
    [property: Description("The tags tag and untag take, while the record can be prepared; empty otherwise.")] IReadOnlyList<ImageTagVocabularyItem> TagOptions,
    string CorrelationId);

internal sealed record PreCaseImageActionToolResult(
    Guid IntakeAssetId,
    string Action,
    [property: Description("Clockwise rotation in degrees: 0, 90, 180 or 270.")] int Rotation,
    [property: Description("The recorded crop as fractions of the rotated image; null is the whole frame.")] ImageCropToolInput? Crop,
    [property: Description("The preparation version as it stands after the change.")] long PreparationVersion,
    bool IsPrepared,
    IReadOnlyList<ImageTagAssignment> Tags,
    string OperationKey);

/// <summary>
/// Crop and tag on a pre-Case photograph (v26) for the Automation Actor: the
/// photographs of a Vehicle images record or an Unidentified item as its page
/// shows them, and the viewer's Crop (Apply / Clear) and Tag, through the same
/// Core commands (<see cref="ISavePreCaseImageCrop"/>, <see cref="ITagPreCaseImage"/>)
/// under <c>automation.intake</c>. A pre-Case record has no edit lease: the
/// guards are Core's, the record's own state and the image's version.
/// </summary>
[McpServerToolType]
internal sealed class PreCaseImageMcpTools(
    IImageIntakeQueries imageIntakes,
    GetUnidentifiedItemContext unidentifiedContexts,
    IGetPreCaseImagePreparations preparations,
    ISavePreCaseImageCrop saveCrop,
    ITagPreCaseImage tagImage,
    IReadImageTagVocabulary tagVocabulary,
    AutomationMcpAuditor auditor)
{
    private const string NotShownRefusal = "The photograph is not one this record shows; pegasus_pre_case_image_get lists them.";

    [McpServerTool(
        Name = "pegasus_pre_case_image_get",
        Title = "Read the photographs of a Vehicle images or Unidentified record",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Reads the photographs on one Vehicle images record (recordKind ImageIntake) or Unidentified item (recordKind Unidentified) that carry a retained asset, as its page shows them: for each, the receipt it came from, the intakeAssetId pegasus_pre_case_image_action and pegasus_received_file_download take, its recorded crop, rotation, tags and preparation version. canPrepare says whether crop and tag are offered: while a Vehicle images record awaits its Case, or an Unidentified item is open and still holds its photographs, which Register images hands to its Vehicle images record. tagOptions lists the tags tag and untag take, while the record can be prepared.")]
    public async Task<PreCaseImageToolDetail> GetAsync(
        [Description(AutomationIntakeRecords.RecordKindDescription)] string recordKind,
        [Description(AutomationIntakeRecords.RecordIdDescription)] Guid recordId,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_pre_case_image_get",
            AutomationMcpAuditor.Resource(recordId),
            async context =>
            {
                var record = await AutomationIntakeRecords.ResolveAsync(
                    AutomationIntakeRecords.ParseKind(recordKind),
                    recordId,
                    imageIntakes,
                    unidentifiedContexts,
                    context.Actor,
                    cancellationToken);
                var images = await ImagesAsync(record, context.Actor, cancellationToken);
                return new PreCaseImageToolDetail(
                    record.Kind.ToString(),
                    record.Id,
                    record.Reference,
                    record.State,
                    record.OffersPreparation && images.Length > 0,
                    images,
                    record.OffersPreparation && images.Length > 0
                        ? (await tagVocabulary.ListAsync(cancellationToken))
                            .Select(tag => new ImageTagVocabularyItem(tag.Id, tag.Name, tag.Colour.ToString(), tag.IsBuiltIn))
                            .ToArray()
                        : [],
                    context.TraceIdentifier);
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_pre_case_image_action",
        Title = "Crop or tag a pre-Case photograph",
        ReadOnly = false,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("One change to a photograph of one Vehicle images record (recordKind ImageIntake) or Unidentified item (recordKind Unidentified) that the record shows, as its viewer's Crop and Tag do: name the record and the photograph's intakeAssetId from pegasus_pre_case_image_get. crop records the clockwise rotation and the crop rectangle as fractions of the rotated image; either may come alone, and without a rectangle the photograph keeps its whole frame. clear_crop removes both and leaves the whole frame. Each takes the image's preparationVersion from pegasus_pre_case_image_get, and on a fresh change a stale value is refused. tag puts a tag from tagOptions on the photograph and untag takes it off; neither takes a version. A fresh change is refused on a merged or closed record, and on an Unidentified item that is resolved or whose photographs a Vehicle images record holds, even once it is reopened. Requires a mcp:-prefixed operation key. A repeat of a recorded key, by the same caller for the same photograph and the same change, writes nothing and is answered with the preparation as it stands, whatever preparationVersion it carries. Returns the photograph's preparation as it stands.")]
    public async Task<PreCaseImageActionToolResult> ActAsync(
        [Description(AutomationIntakeRecords.RecordKindDescription)] string recordKind,
        [Description(AutomationIntakeRecords.RecordIdDescription)] Guid recordId,
        [Description("The photograph's intakeAssetId from pegasus_pre_case_image_get.")] Guid intakeAssetId,
        [Description("crop, clear_crop, tag or untag.")] string action,
        [Description(AutomationToolText.OperationKey)] string operationKey,
        [Description("crop and clear_crop: the image's preparationVersion from pegasus_pre_case_image_get; a stale value fails closed on a fresh change.")] long? expectedVersion = null,
        [Description("crop only: clockwise rotation in degrees, 0, 90, 180 or 270; omit for none.")] int rotation = 0,
        [Description("crop only: the crop rectangle as fractions of the rotated image.")] ImageCropToolInput? crop = null,
        [Description("tag and untag only: the tag's tagId from pegasus_pre_case_image_get tagOptions.")] Guid? tagId = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_pre_case_image_action",
            AutomationMcpAuditor.Resource(intakeAssetId),
            operationKey,
            async (context, key) =>
            {
                var id = AutomationMcpErrors.RequireId(intakeAssetId, "image identifier");
                var act = action?.Trim() ?? string.Empty;
                SavePreCaseImageCropRequest? cropRequest = null;
                var apply = act == "tag" || act == "untag";
                switch (act)
                {
                    case "crop":
                        // As the page's Apply: a rotation or a rectangle, or both;
                        // without a rectangle the whole frame stands.
                        if (tagId is not null || expectedVersion is null || (crop is null && rotation == 0))
                        {
                            throw new McpException("crop takes expectedVersion and a rotation or a crop rectangle, and no tagId.");
                        }

                        cropRequest = new SavePreCaseImageCropRequest(
                            id,
                            expectedVersion.Value,
                            (CaseAssetRotation)rotation,
                            crop is null ? CaseAssetCrop.Full : new CaseAssetCrop(crop.Left, crop.Top, crop.Width, crop.Height),
                            context.Actor,
                            key);
                        break;
                    case "clear_crop":
                        if (tagId is not null || crop is not null || rotation != 0 || expectedVersion is null)
                        {
                            throw new McpException("clear_crop takes expectedVersion, and no rotation, crop or tagId.");
                        }

                        cropRequest = new SavePreCaseImageCropRequest(
                            id, expectedVersion.Value, CaseAssetRotation.None, CaseAssetCrop.Full, context.Actor, key);
                        break;
                    case "tag":
                    case "untag":
                        break;
                    default:
                        throw new McpException("action must be crop, clear_crop, tag or untag.");
                }

                if (apply && (expectedVersion is not null || crop is not null || rotation != 0))
                {
                    throw new McpException("tag and untag take tagId, and no expectedVersion, rotation or crop.");
                }

                var tagIdentifier = apply
                    ? AutomationMcpErrors.RequireId(
                        tagId ?? throw new McpException("tag and untag take tagId, and no expectedVersion, rotation or crop."),
                        "tag identifier")
                    : Guid.Empty;

                // Only a photograph the named record shows is offered, as on its
                // page. Core then answers an exact replay of the key, checks that
                // the record named still holds the photograph, its state and the
                // version: once Register images has resolved an Unidentified item,
                // its Vehicle images record owns the preparation.
                var record = await AutomationIntakeRecords.ResolveAsync(
                    AutomationIntakeRecords.ParseKind(recordKind),
                    recordId,
                    imageIntakes,
                    unidentifiedContexts,
                    context.Actor,
                    cancellationToken);
                if (!(await ImagesAsync(record, context.Actor, cancellationToken)).Any(image => image.IntakeAssetId == id))
                {
                    throw new McpException(NotShownRefusal);
                }

                PreCaseImagePreparation preparation;
                if (!apply)
                {
                    preparation = await SaveAsync(cropRequest! with { NamedRecord = record.Record }, cancellationToken);
                }
                else
                {
                    try
                    {
                        preparation = await tagImage.ExecuteAsync(
                            new TagPreCaseImageRequest(id, tagIdentifier, act == "tag", context.Actor, key)
                            {
                                NamedRecord = record.Record
                            },
                            cancellationToken);
                    }
                    catch (KeyNotFoundException exception)
                    {
                        // The store names an image that is not there; its
                        // sentence is the refusal, not a generic failure.
                        throw new McpException(exception.Message);
                    }
                }

                return new PreCaseImageActionToolResult(
                    id,
                    act,
                    (int)preparation.Rotation,
                    CropOf(preparation.Crop),
                    preparation.Version,
                    preparation.IsPrepared,
                    preparation.Tags,
                    key);
            },
            cancellationToken);
    }

    /// <summary>
    /// The photographs that carry a retained asset, in the order the page
    /// shows them: the record's own images for Vehicle images, every material
    /// receipt's selected photographs for an Unidentified item.
    /// </summary>
    private async Task<PreCaseImageToolItem[]> ImagesAsync(
        ResolvedIntakeRecord record,
        ActionActor actor,
        CancellationToken cancellationToken)
    {
        Photograph[] photographs;
        if (record.Kind == IntakeRecordKind.ImageIntake)
        {
            photographs = (await imageIntakes.ListImagesAsync(record.Id, cancellationToken))
                .Where(image => image.AssetId.HasValue)
                .Select(image => new Photograph(
                    image.ReceiptId,
                    image.AssetId!.Value,
                    image.FileName,
                    image.MediaType,
                    image.CustodyState.ToString()))
                .ToArray();
        }
        else
        {
            // The item's context came with the record; the photographs are its
            // material receipts' selected images, each under its own receipt.
            var context = record.Unidentified!;
            IReadOnlyList<IntakeReceipt> receipts = context.Receipt is { } single ? [single] : context.MemberReceipts;
            photographs = receipts
                .SelectMany(receipt => InstructionEvidenceImages.Select(receipt.AssetRecords)
                    .Select(asset => new Photograph(receipt.Id, asset.Id, asset.FileName, asset.MediaType, asset.CustodyState.ToString())))
                .ToArray();
        }

        var recorded = await preparations.ExecuteAsync(
            actor, photographs.Select(photograph => photograph.AssetId).ToArray(), cancellationToken);
        return photographs
            .Select(photograph => ItemOf(
                photograph,
                recorded.GetValueOrDefault(photograph.AssetId) ?? PreCaseImagePreparation.Original(photograph.AssetId)))
            .ToArray();
    }

    private async Task<PreCaseImagePreparation> SaveAsync(
        SavePreCaseImageCropRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            return await saveCrop.ExecuteAsync(request, cancellationToken);
        }
        catch (KeyNotFoundException exception)
        {
            // The store names an image that is not there; its sentence is the
            // refusal, not a generic failure.
            throw new McpException(exception.Message);
        }
    }

    private static PreCaseImageToolItem ItemOf(Photograph photograph, PreCaseImagePreparation preparation) => new(
        photograph.ReceiptId,
        photograph.AssetId,
        photograph.FileName,
        photograph.MediaType,
        photograph.CustodyState,
        (int)preparation.Rotation,
        CropOf(preparation.Crop),
        preparation.Version,
        preparation.IsPrepared,
        preparation.Tags);

    /// <summary>The recorded crop, or null for the whole frame.</summary>
    private static ImageCropToolInput? CropOf(CaseAssetCrop crop) =>
        crop.IsFull ? null : new ImageCropToolInput(crop.Left, crop.Top, crop.Width, crop.Height);

    private readonly record struct Photograph(
        Guid ReceiptId,
        Guid AssetId,
        string FileName,
        string MediaType,
        string CustodyState);
}
