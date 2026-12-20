using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Documents;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Web.Mcp;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Caller evidence for crop and tag on a pre-Case photograph through the
/// Automation MCP: the same Core commands and refusals the record pages'
/// viewer meets (<see cref="PreCaseImagePreparationWebTests"/>), under
/// <c>automation.intake</c>, on an Unidentified item, an upload group and a
/// Vehicle images record.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class AutomationPreCaseImageIngressTests
{
    private static readonly Guid Overview = ImageTagVocabulary.OverviewId;

    [Fact]
    public async Task TheActorCropsClearsAndTagsAPhotographOfAnUnidentifiedItem()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        using var mcpFactory = WithAutomationMcp(factory);
        using var staff = IntakeWebDriver.CreateClient(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.IntakeScope);
        var (itemId, reference, receiptId, assetId) = await UploadOneAsync(mcpFactory, staff);

        var casesOnly = await RequestTokenAsync(client, AutomationMcp.CasesScope);
        foreach (var (rpcId, tool) in new[] { (1, "pegasus_pre_case_image_get"), (2, "pegasus_pre_case_image_action") })
        {
            using var denied = await PostMcpAsync(client, casesOnly, ToolCallPayload(rpcId, tool, new
            {
                recordKind = "Unidentified",
                recordId = itemId,
                intakeAssetId = assetId,
                action = "tag",
                tagId = Overview,
                operationKey = "mcp:pre-case-scope"
            }));
            await AssertScopeDeniedAsync(denied, AutomationMcp.IntakeScope);
        }
        Assert.Equal(2, await CountScopeDenialsAsync(factory));

        // The record kind is a name alone: a number or another spelling is
        // refused before anything is read.
        foreach (var recordKind in new[] { "1", "ImageIntake,Unidentified", "Photographs" })
        {
            using var refused = await PostMcpAsync(client, token, ToolCallPayload(20, "pegasus_pre_case_image_get", new
            {
                recordKind,
                recordId = itemId
            }));
            Assert.Contains("recordKind must be ImageIntake or Unidentified.", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        // Nothing is recorded on the photograph yet: whole frame, no rotation,
        // version 0, and the record is open so the Tag select's tags are offered.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_pre_case_image_get", new
        {
            recordKind = "Unidentified",
            recordId = itemId
        })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal("Unidentified", detail.GetProperty("recordKind").GetString());
            Assert.Equal(reference, detail.GetProperty("reference").GetString());
            Assert.True(detail.GetProperty("canPrepare").GetBoolean());
            var image = Assert.Single(detail.GetProperty("images").EnumerateArray());
            Assert.Equal(receiptId, image.GetProperty("receiptId").GetGuid());
            Assert.Equal(assetId, image.GetProperty("intakeAssetId").GetGuid());
            Assert.Equal("vehicle.png", image.GetProperty("fileName").GetString());
            Assert.Equal(0, image.GetProperty("rotation").GetInt32());
            Assert.Equal(JsonValueKind.Null, image.GetProperty("crop").ValueKind);
            Assert.Equal(0, image.GetProperty("preparationVersion").GetInt64());
            Assert.False(image.GetProperty("isPrepared").GetBoolean());
            Assert.Empty(image.GetProperty("tags").EnumerateArray());
            Assert.Contains(
                detail.GetProperty("tagOptions").EnumerateArray(),
                option => option.GetProperty("tagId").GetGuid() == Overview);
        }

        foreach (var (rpcId, arguments, refusal) in new (int, object, string)[]
        {
            (4, new { intakeAssetId = assetId, action = "watermark", operationKey = "mcp:pre-case-unknown" },
                "action must be crop, clear_crop, tag or untag."),
            (5, new { intakeAssetId = assetId, action = "crop", expectedVersion = 0, operationKey = "mcp:pre-case-no-crop" },
                "crop takes expectedVersion, rotation and crop, and no tagId."),
            (6, new { intakeAssetId = assetId, action = "tag", operationKey = "mcp:pre-case-no-tag" },
                "tag and untag take tagId, and no expectedVersion, rotation or crop.")
        })
        {
            using var refused = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_pre_case_image_action", arguments));
            Assert.Contains(refusal, await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(7, "pegasus_pre_case_image_action", new
        {
            intakeAssetId = assetId,
            action = "crop",
            expectedVersion = 0,
            rotation = 90,
            crop = new { left = 0.1m, top = 0.2m, width = 0.5m, height = 0.6m },
            operationKey = "mcp:pre-case-crop"
        })))
        {
            var result = await ReadStructuredContentAsync(response);
            Assert.Equal("crop", result.GetProperty("action").GetString());
            Assert.Equal(assetId, result.GetProperty("intakeAssetId").GetGuid());
            Assert.Equal(90, result.GetProperty("rotation").GetInt32());
            Assert.Equal(0.1m, result.GetProperty("crop").GetProperty("left").GetDecimal());
            Assert.Equal(0.6m, result.GetProperty("crop").GetProperty("height").GetDecimal());
            Assert.Equal(1, result.GetProperty("preparationVersion").GetInt64());
            Assert.True(result.GetProperty("isPrepared").GetBoolean());
        }

        // The version the caller first read is stale once the crop is saved.
        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(8, "pegasus_pre_case_image_action", new
        {
            intakeAssetId = assetId,
            action = "clear_crop",
            expectedVersion = 0,
            operationKey = "mcp:pre-case-stale"
        })))
        {
            Assert.Contains(
                "This image's crop changed while you were working. Reload and try again.",
                await ReadErrorTextAsync(refused),
                StringComparison.Ordinal);
        }

        foreach (var (rpcId, action, refusal) in new (int, string, string?)[]
        {
            (9, "tag", null),
            (10, "tag", "This image already carries that tag."),
            (11, "untag", null),
            (12, "untag", "This image does not carry that tag.")
        })
        {
            using var response = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_pre_case_image_action", new
            {
                intakeAssetId = assetId,
                action,
                tagId = Overview,
                operationKey = $"mcp:pre-case-{action}-{rpcId}"
            }));
            if (refusal is null)
            {
                var result = await ReadStructuredContentAsync(response);
                Assert.Equal(action, result.GetProperty("action").GetString());
                Assert.Equal(action == "tag" ? 1 : 0, result.GetProperty("tags").GetArrayLength());
                // A tag takes no version and moves none.
                Assert.Equal(1, result.GetProperty("preparationVersion").GetInt64());
            }
            else
            {
                Assert.Contains(refusal, await ReadErrorTextAsync(response), StringComparison.Ordinal);
            }
        }

        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(13, "pegasus_pre_case_image_action", new
        {
            intakeAssetId = Guid.NewGuid(),
            action = "crop",
            expectedVersion = 0,
            crop = new { left = 0m, top = 0m, width = 1m, height = 1m },
            operationKey = "mcp:pre-case-no-image"
        })))
        {
            Assert.Contains("The image is unavailable.", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(14, "pegasus_pre_case_image_action", new
        {
            intakeAssetId = assetId,
            action = "tag",
            tagId = Guid.NewGuid(),
            operationKey = "mcp:pre-case-no-tag-definition"
        })))
        {
            Assert.Contains("The image tag is unavailable.", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(15, "pegasus_pre_case_image_action", new
        {
            intakeAssetId = assetId,
            action = "clear_crop",
            expectedVersion = 1,
            operationKey = "mcp:pre-case-clear"
        })))
        {
            var result = await ReadStructuredContentAsync(response);
            Assert.Equal(JsonValueKind.Null, result.GetProperty("crop").ValueKind);
            Assert.Equal(0, result.GetProperty("rotation").GetInt32());
            Assert.Equal(2, result.GetProperty("preparationVersion").GetInt64());
            Assert.False(result.GetProperty("isPrepared").GetBoolean());
        }

        // A closed item keeps what was prepared readable, without the tools.
        long version;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(16, "pegasus_unidentified_get", new { reference })))
        {
            version = (await ReadStructuredContentAsync(response)).GetProperty("item").GetProperty("version").GetInt64();
        }

        using (var closed = await PostMcpAsync(client, token, ToolCallPayload(17, "pegasus_unidentified_resolve", new
        {
            reference,
            expectedVersion = version,
            reason = "Not ours.",
            targetKind = "Closed",
            operationKey = "mcp:pre-case-close"
        })))
        {
            _ = await ReadStructuredContentAsync(closed);
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(18, "pegasus_pre_case_image_get", new
        {
            recordKind = "Unidentified",
            recordId = itemId
        })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.False(detail.GetProperty("canPrepare").GetBoolean());
            Assert.Empty(detail.GetProperty("tagOptions").EnumerateArray());
            Assert.Equal(2, Assert.Single(detail.GetProperty("images").EnumerateArray()).GetProperty("preparationVersion").GetInt64());
        }

        using var late = await PostMcpAsync(client, token, ToolCallPayload(19, "pegasus_pre_case_image_action", new
        {
            intakeAssetId = assetId,
            action = "tag",
            tagId = Overview,
            operationKey = "mcp:pre-case-closed"
        }));
        _ = await ReadErrorTextAsync(late);
    }

    [Fact]
    public async Task AnUploadGroupsPhotographsAreReadByTheirOwnReceiptsAndPreparedOneAtATime()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        using var mcpFactory = WithAutomationMcp(factory);
        using var staff = IntakeWebDriver.CreateClient(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.IntakeScope);
        var png = Convert.FromBase64String(MultiFormatFixture.TinyPngBase64);
        var form = await IntakeWebDriver.GetUploadFormTokensAsync(staff);
        var upload = await IntakeWebDriver.PostUploadManyAsync(
            staff,
            form.AntiforgeryToken,
            form.ExternalReceiptToken,
            [
                ("first.png", "image/png", png),
                ("second.png", "image/png", png)
            ]);
        var groupId = Guid.Parse(upload.Location!.OriginalString.Split('/').Last());
        await IntakeWebDriver.ProcessQueuedAsync(mcpFactory, upload);
        Guid itemId;
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(scope.ServiceProvider);
            var item = Assert.IsType<UnidentifiedItem>(await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>()
                .GetByOriginAsync(UnidentifiedOrigin.SubmissionGroup(groupId), CancellationToken.None));
            itemId = item.Id;
        }

        // Each member's photograph is its own receipt's, so the identifiers carry
        // through to the change.
        JsonElement first;
        Guid secondAssetId;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_pre_case_image_get", new
        {
            recordKind = "Unidentified",
            recordId = itemId
        })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.True(detail.GetProperty("canPrepare").GetBoolean());
            var images = detail.GetProperty("images").EnumerateArray().ToArray();
            Assert.Equal(2, images.Length);
            Assert.Equal(2, images.Select(image => image.GetProperty("receiptId").GetGuid()).Distinct().Count());
            Assert.Equal(2, images.Select(image => image.GetProperty("intakeAssetId").GetGuid()).Distinct().Count());
            Assert.Equal(
                ["first.png", "second.png"],
                images.Select(image => image.GetProperty("fileName").GetString()!).ToArray());
            first = images[0];
            secondAssetId = images[1].GetProperty("intakeAssetId").GetGuid();
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_pre_case_image_action", new
        {
            intakeAssetId = secondAssetId,
            action = "tag",
            tagId = Overview,
            operationKey = "mcp:pre-case-group-tag"
        })))
        {
            _ = await ReadStructuredContentAsync(response);
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_pre_case_image_get", new
        {
            recordKind = "Unidentified",
            recordId = itemId
        })))
        {
            var images = (await ReadStructuredContentAsync(response)).GetProperty("images").EnumerateArray().ToArray();
            Assert.Empty(images[0].GetProperty("tags").EnumerateArray());
            Assert.Equal(Overview, Assert.Single(images[1].GetProperty("tags").EnumerateArray()).GetProperty("tagId").GetGuid());
            Assert.Equal(first.GetProperty("intakeAssetId").GetGuid(), images[0].GetProperty("intakeAssetId").GetGuid());
        }
    }

    [Fact]
    public async Task AVehicleImagesRecordOffersPreparationWhileItAwaitsInstructionAndRefusesOnceClosed()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        using var mcpFactory = WithAutomationMcp(factory);
        using var staff = IntakeWebDriver.CreateClient(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.IntakeScope);
        var (imageIntakeId, version, receiptId) = await AutomationIntakeRecordIngressTests.RegisterRecordAsync(
            mcpFactory, staff, client, token, "pre-case");

        Guid assetId;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_pre_case_image_get", new
        {
            recordKind = "ImageIntake",
            recordId = imageIntakeId
        })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal("AwaitingInstruction", detail.GetProperty("state").GetString());
            Assert.True(detail.GetProperty("canPrepare").GetBoolean());
            var image = Assert.Single(detail.GetProperty("images").EnumerateArray());
            Assert.Equal(receiptId, image.GetProperty("receiptId").GetGuid());
            assetId = image.GetProperty("intakeAssetId").GetGuid();
            Assert.NotEqual(Guid.Empty, assetId);
        }

        // Core's own refusals of an impossible crop and rotation.
        foreach (var (rpcId, arguments, refusal) in new (int, object, string)[]
        {
            (2, new { intakeAssetId = assetId, action = "crop", expectedVersion = 0,
                crop = new { left = 0.9m, top = 0m, width = 0.5m, height = 1m }, operationKey = "mcp:pre-case-past-edge" },
                "A crop cannot extend past the right edge of the rotated source."),
            (3, new { intakeAssetId = assetId, action = "crop", expectedVersion = 0, rotation = 45,
                crop = new { left = 0m, top = 0m, width = 1m, height = 1m }, operationKey = "mcp:pre-case-tilt" },
                "An unrecognized rotation was supplied.")
        })
        {
            using var refused = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_pre_case_image_action", arguments));
            Assert.Contains(refusal, await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        using (var tagged = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_pre_case_image_action", new
        {
            intakeAssetId = assetId,
            action = "tag",
            tagId = Overview,
            operationKey = "mcp:pre-case-record-tag"
        })))
        {
            _ = await ReadStructuredContentAsync(tagged);
        }

        using (var closed = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_image_intake_action", new
        {
            imageIntakeId,
            action = "close",
            expectedVersion = version,
            reason = "The images belong to no instruction.",
            operationKey = "mcp:pre-case-record-close"
        })))
        {
            Assert.Equal("StaffClosed", (await ReadStructuredContentAsync(closed)).GetProperty("state").GetString());
        }

        // Closure keeps what was prepared readable, without the tools.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(6, "pegasus_pre_case_image_get", new
        {
            recordKind = "ImageIntake",
            recordId = imageIntakeId
        })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal("StaffClosed", detail.GetProperty("state").GetString());
            Assert.False(detail.GetProperty("canPrepare").GetBoolean());
            Assert.Empty(detail.GetProperty("tagOptions").EnumerateArray());
            var image = Assert.Single(detail.GetProperty("images").EnumerateArray());
            Assert.Equal(Overview, Assert.Single(image.GetProperty("tags").EnumerateArray()).GetProperty("tagId").GetGuid());
        }

        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(7, "pegasus_pre_case_image_action", new
        {
            intakeAssetId = assetId,
            action = "untag",
            tagId = Overview,
            operationKey = "mcp:pre-case-record-closed"
        })))
        {
            Assert.Contains(
                "A terminal Image-initiated Case cannot be changed.",
                await ReadErrorTextAsync(refused),
                StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// One uploaded photograph that became an open Unidentified item: the
    /// item's id and reference, and the receipt and asset of its photograph.
    /// </summary>
    private static async Task<(Guid ItemId, string Reference, Guid ReceiptId, Guid AssetId)> UploadOneAsync(
        WebApplicationFactory<Program> mcpFactory,
        HttpClient staff)
    {
        var upload = await IntakeWebDriver.UploadAndProcessAsync(
            mcpFactory,
            staff,
            "vehicle.png",
            "image/png",
            Convert.FromBase64String(MultiFormatFixture.TinyPngBase64),
            Guid.NewGuid().ToString("N"));
        var receiptId = IntakeWebDriver.ReceiptId(upload);
        await using var scope = mcpFactory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var receipt = await services.GetRequiredService<IIntakeReceiptQueries>().GetAsync(receiptId, CancellationToken.None);
        var asset = IntakeFileIdentity.SourceAsset(Assert.IsType<IntakeReceipt>(receipt));
        var item = Assert.IsType<UnidentifiedItem>(await services.GetRequiredService<IUnidentifiedStore>()
            .GetByOriginAsync(UnidentifiedOrigin.Receipt(receiptId), CancellationToken.None));
        return (item.Id, item.Reference, receiptId, Assert.IsType<IntakeAssetRecord>(asset).Id);
    }
}
