using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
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
    private const string KindRefusal = "recordKind must be ImageIntake or Unidentified.";

    private const string NotShownRefusal = "The photograph is not one this record shows; pegasus_pre_case_image_get lists them.";

    private const string ChangedKeyRefusal = "The document operation key was already used for a different audited action.";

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
        foreach (var (rpcId, recordKind) in new[] { (20, "1"), (21, "ImageIntake,Unidentified"), (22, "Photographs") })
        {
            using (var refused = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_pre_case_image_get", new
            {
                recordKind,
                recordId = itemId
            })))
            {
                Assert.Contains(KindRefusal, await ReadErrorTextAsync(refused), StringComparison.Ordinal);
            }

            using (var refused = await PostMcpAsync(client, token, ToolCallPayload(rpcId + 10, "pegasus_pre_case_image_action", new
            {
                recordKind,
                recordId = itemId,
                intakeAssetId = assetId,
                action = "tag",
                tagId = Overview,
                operationKey = $"mcp:pre-case-kind-{rpcId}"
            })))
            {
                Assert.Contains(KindRefusal, await ReadErrorTextAsync(refused), StringComparison.Ordinal);
            }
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
            (4, Change(itemId, assetId, "watermark", "mcp:pre-case-unknown"),
                "action must be crop, clear_crop, tag or untag."),
            (5, Change(itemId, assetId, "crop", "mcp:pre-case-no-crop", expectedVersion: 0),
                "crop takes expectedVersion and a rotation or a crop rectangle, and no tagId."),
            (6, Change(itemId, assetId, "tag", "mcp:pre-case-no-tag"),
                "tag and untag take tagId, and no expectedVersion, rotation or crop."),
            (7, Change(itemId, assetId, "clear_crop", "mcp:pre-case-clear-rotated", expectedVersion: 0, rotation: 90),
                "clear_crop takes expectedVersion, and no rotation, crop or tagId."),
            (8, Change(itemId, assetId, "crop", "mcp:pre-case-crop-with-tag", expectedVersion: 0, rotation: 90, tagId: Overview),
                "crop takes expectedVersion and a rotation or a crop rectangle, and no tagId.")
        })
        {
            using var refused = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_pre_case_image_action", arguments));
            Assert.Contains(refusal, await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        // The refusals wrote nothing.
        await AssertPreparationAsync(mcpFactory, assetId, version: 0, rotation: 0, prepared: false);

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(10, "pegasus_pre_case_image_action", Change(
            itemId, assetId, "crop", "mcp:pre-case-crop",
            expectedVersion: 0,
            rotation: 90,
            crop: new { left = 0.1m, top = 0.2m, width = 0.5m, height = 0.6m }))))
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
        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(11, "pegasus_pre_case_image_action", Change(
            itemId, assetId, "clear_crop", "mcp:pre-case-stale", expectedVersion: 0))))
        {
            Assert.Contains(
                "This image's crop changed while you were working. Reload and try again.",
                await RefusalTextAsync(refused),
                StringComparison.Ordinal);
        }

        // The same key with the same change is answered again with the preparation
        // as it stands and writes nothing; the same key with another change is refused.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(12, "pegasus_pre_case_image_action", Change(
            itemId, assetId, "crop", "mcp:pre-case-crop",
            expectedVersion: 0,
            rotation: 90,
            crop: new { left = 0.1m, top = 0.2m, width = 0.5m, height = 0.6m }))))
        {
            var replay = await ReadStructuredContentAsync(response);
            Assert.Equal(1, replay.GetProperty("preparationVersion").GetInt64());
            Assert.Equal(90, replay.GetProperty("rotation").GetInt32());
        }

        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(13, "pegasus_pre_case_image_action", Change(
            itemId, assetId, "crop", "mcp:pre-case-crop",
            expectedVersion: 1,
            rotation: 90,
            crop: new { left = 0.2m, top = 0.2m, width = 0.5m, height = 0.6m }))))
        {
            Assert.Contains(ChangedKeyRefusal, await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        foreach (var (rpcId, action, key, refusal) in new (int, string, string, string?)[]
        {
            (12, "tag", "mcp:pre-case-tag", null),
            (13, "tag", "mcp:pre-case-tag", null),
            (14, "tag", "mcp:pre-case-second-tag", "This image already carries that tag."),
            (15, "untag", "mcp:pre-case-tag", ChangedKeyRefusal),
            (16, "untag", "mcp:pre-case-untag", null),
            (17, "untag", "mcp:pre-case-untag", null),
            (18, "untag", "mcp:pre-case-second-untag", "This image does not carry that tag.")
        })
        {
            using var response = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_pre_case_image_action", Change(
                itemId, assetId, action, key, tagId: Overview)));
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

        // A tag's key retried after the tag was taken off is answered with the
        // preparation as it stands, with no tag, and writes nothing. This is the
        // exception to a repeat getting its first answer again; it is with the lead.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(26, "pegasus_pre_case_image_action", Change(
            itemId, assetId, "tag", "mcp:pre-case-tag", tagId: Overview))))
        {
            var replay = await ReadStructuredContentAsync(response);
            Assert.Empty(replay.GetProperty("tags").EnumerateArray());
            Assert.Equal(1, replay.GetProperty("preparationVersion").GetInt64());
        }

        await AssertPreparationAsync(mcpFactory, assetId, version: 1, rotation: 90, prepared: true);

        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(19, "pegasus_pre_case_image_action", Change(
            itemId, Guid.NewGuid(), "crop", "mcp:pre-case-no-image",
            expectedVersion: 0,
            crop: new { left = 0m, top = 0m, width = 1m, height = 1m }))))
        {
            Assert.Contains(NotShownRefusal, await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(21, "pegasus_pre_case_image_action", Change(
            itemId, assetId, "tag", "mcp:pre-case-no-tag-definition", tagId: Guid.NewGuid()))))
        {
            Assert.Contains("The image tag is unavailable.", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(22, "pegasus_pre_case_image_action", Change(
            itemId, assetId, "clear_crop", "mcp:pre-case-clear", expectedVersion: 1))))
        {
            var result = await ReadStructuredContentAsync(response);
            Assert.Equal(JsonValueKind.Null, result.GetProperty("crop").ValueKind);
            Assert.Equal(0, result.GetProperty("rotation").GetInt32());
            Assert.Equal(2, result.GetProperty("preparationVersion").GetInt64());
            Assert.False(result.GetProperty("isPrepared").GetBoolean());
        }

        // A crop's key retried after the clear reads the cleared preparation and
        // writes nothing, whatever preparationVersion it carries: the repeat is
        // matched on the key and the change alone. With the lead, as above.
        foreach (var expectedVersion in new long[] { 0, 99 })
        {
            using (var response = await PostMcpAsync(client, token, ToolCallPayload(30 + (int)expectedVersion, "pegasus_pre_case_image_action", Change(
                itemId, assetId, "crop", "mcp:pre-case-crop",
                expectedVersion: expectedVersion,
                rotation: 90,
                crop: new { left = 0.1m, top = 0.2m, width = 0.5m, height = 0.6m }))))
            {
                var replay = await ReadStructuredContentAsync(response);
                Assert.Equal(JsonValueKind.Null, replay.GetProperty("crop").ValueKind);
                Assert.Equal(0, replay.GetProperty("rotation").GetInt32());
                Assert.Equal(2, replay.GetProperty("preparationVersion").GetInt64());
            }
        }

        await AssertPreparationAsync(mcpFactory, assetId, version: 2, rotation: 0, prepared: false);

        // A closed item keeps what was prepared readable, without the tools.
        long version;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(23, "pegasus_unidentified_get", new { reference })))
        {
            version = (await ReadStructuredContentAsync(response)).GetProperty("item").GetProperty("version").GetInt64();
        }

        using (var closed = await PostMcpAsync(client, token, ToolCallPayload(24, "pegasus_unidentified_resolve", new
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

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(25, "pegasus_pre_case_image_get", new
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

        using var late = await PostMcpAsync(client, token, ToolCallPayload(26, "pegasus_pre_case_image_action", Change(
            itemId, assetId, "tag", "mcp:pre-case-closed", tagId: Overview)));
        _ = await ReadErrorTextAsync(late);
    }

    /// <summary>
    /// Only a photograph the named record shows is changed: another record's
    /// photograph, and a retained image no record shows (an instruction
    /// e-mail's photograph), are refused. When Register images moves the
    /// photographs to a Vehicle images record, the preparation goes with them,
    /// a retry of the crop's key is answered again through the record, and the
    /// record owns the changes from then on.
    /// </summary>
    [Fact]
    public async Task OnlyAPhotographTheRecordShowsIsChangedAndThePreparationFollowsRegisterImages()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        using var mcpFactory = WithAutomationMcp(factory);
        using var staff = IntakeWebDriver.CreateClient(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.IntakeScope);
        var (firstItem, firstReference, _, firstAsset) = await UploadOneAsync(mcpFactory, staff);
        var (secondItem, _, _, secondAsset) = await UploadOneAsync(mcpFactory, staff);
        var (_, bareItem, _) = await UnidentifiedRecordWebTests.SeedOpenItemAsync(
            factory, UnidentifiedReasonCode.UnreadableOrCorruptContent);

        // An instruction e-mail's own photograph is retained with no record
        // behind it.
        var instruction = IntakeTestEvidence.CreateEmail(
            "instruction.eml",
            "Please see the attached instruction.",
            attachments:
            [
                ("instruction.pdf", "application/pdf",
                    IntakeTestEvidence.CreateDefinitiveQdosInstructionDocument(
                        claimantName: "Fixture Claimant", claimNumber: "MCP-OWNERLESS", registration: "AB12 CDE")),
                ("photo.jpg", "image/jpeg", MultiFormatFixture.Photograph(7))
            ]);
        var uploaded = await IntakeWebDriver.UploadAndProcessAsync(mcpFactory, staff, instruction.FileName, instruction.MediaType, instruction.Content);
        Guid ownerlessAsset;
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            var receipt = await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(IntakeWebDriver.ReceiptId(uploaded), CancellationToken.None);
            ownerlessAsset = Assert.Single(Assert.IsType<IntakeReceipt>(receipt).AssetRecords,
                asset => InstructionEvidenceImages.IsImage(asset.MediaType)).Id;
        }

        // An open item with no photograph offers nothing.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_pre_case_image_get", new
        {
            recordKind = "Unidentified",
            recordId = bareItem
        })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal("Open", detail.GetProperty("state").GetString());
            Assert.Empty(detail.GetProperty("images").EnumerateArray());
            Assert.False(detail.GetProperty("canPrepare").GetBoolean());
            Assert.Empty(detail.GetProperty("tagOptions").EnumerateArray());
        }

        foreach (var (rpcId, recordId, assetId) in new[] { (2, firstItem, secondAsset), (3, firstItem, ownerlessAsset), (4, bareItem, firstAsset) })
        {
            using var refused = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_pre_case_image_action", Change(
                recordId, assetId, "tag", $"mcp:pre-case-foreign-{rpcId}", tagId: Overview)));
            Assert.Contains(NotShownRefusal, await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        await AssertPreparationAsync(mcpFactory, secondAsset, version: 0, rotation: 0, prepared: false);
        await AssertPreparationAsync(mcpFactory, ownerlessAsset, version: 0, rotation: 0, prepared: false);

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_pre_case_image_action", Change(
            firstItem, firstAsset, "crop", "mcp:pre-case-before-register", expectedVersion: 0, rotation: 90))))
        {
            // A rotation alone is the page's Apply without a rectangle: the whole frame stands.
            var result = await ReadStructuredContentAsync(response);
            Assert.Equal(90, result.GetProperty("rotation").GetInt32());
            Assert.Equal(JsonValueKind.Null, result.GetProperty("crop").ValueKind);
            Assert.Equal(1, result.GetProperty("preparationVersion").GetInt64());
        }

        Guid imageIntakeId;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(6, "pegasus_unidentified_action", new
        {
            reference = firstReference,
            action = "register_images",
            reason = "The Actor read the registration from the image.",
            vehicleRegistration = "gh12 jkl",
            operationKey = "mcp:pre-case-register"
        })))
        {
            imageIntakeId = (await ReadStructuredContentAsync(response)).GetProperty("imageIntakeId").GetGuid();
        }

        // The Vehicle images record now owns the preparation.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(7, "pegasus_pre_case_image_get", new
        {
            recordKind = "ImageIntake",
            recordId = imageIntakeId
        })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.True(detail.GetProperty("canPrepare").GetBoolean());
            var image = Assert.Single(detail.GetProperty("images").EnumerateArray());
            Assert.Equal(firstAsset, image.GetProperty("intakeAssetId").GetGuid());
            Assert.Equal(90, image.GetProperty("rotation").GetInt32());
            Assert.Equal(1, image.GetProperty("preparationVersion").GetInt64());
        }

        // The item no longer holds the preparation. The key answered before the move
        // is still answered in its name; a fresh change in its name is refused by Core
        // and writes nothing.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(10, "pegasus_pre_case_image_action", Change(
            firstItem, firstAsset, "crop", "mcp:pre-case-before-register", expectedVersion: 0, rotation: 90))))
        {
            var replay = await ReadStructuredContentAsync(response);
            Assert.Equal(1, replay.GetProperty("preparationVersion").GetInt64());
        }

        foreach (var (rpcId, arguments) in new (int, object)[]
        {
            (11, Change(firstItem, firstAsset, "tag", "mcp:pre-case-old-item-tag", tagId: Overview)),
            (12, Change(firstItem, firstAsset, "crop", "mcp:pre-case-old-item-crop", expectedVersion: 1, rotation: 180))
        })
        {
            using var refused = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_pre_case_image_action", arguments));
            Assert.Contains(
                "This record no longer holds the photograph's preparation.",
                await RefusalTextAsync(refused),
                StringComparison.Ordinal);
        }

        await AssertPreparationAsync(mcpFactory, firstAsset, version: 1, rotation: 90, prepared: true);

        // The crop's key, retried through the record, is answered again and writes nothing.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(8, "pegasus_pre_case_image_action", Change(
            imageIntakeId, firstAsset, "crop", "mcp:pre-case-before-register", expectedVersion: 0, rotation: 90, recordKind: "ImageIntake"))))
        {
            var replay = await ReadStructuredContentAsync(response);
            Assert.Equal(1, replay.GetProperty("preparationVersion").GetInt64());
        }

        using (var tagged = await PostMcpAsync(client, token, ToolCallPayload(9, "pegasus_pre_case_image_action", Change(
            imageIntakeId, firstAsset, "tag", "mcp:pre-case-after-register", tagId: Overview, recordKind: "ImageIntake"))))
        {
            var result = await ReadStructuredContentAsync(tagged);
            Assert.Equal(Overview, Assert.Single(result.GetProperty("tags").EnumerateArray()).GetProperty("tagId").GetGuid());
        }

        await AssertPreparationAsync(mcpFactory, firstAsset, version: 1, rotation: 90, prepared: true, tags: 1);

        // Reopened, the item is open again but its photographs stay with the
        // Vehicle images record: the item offers nothing and refuses a fresh
        // change in its name, and the record still takes one. Read before any
        // sweep runs.
        long resolvedVersion;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(13, "pegasus_unidentified_get", new { reference = firstReference })))
        {
            resolvedVersion = (await ReadStructuredContentAsync(response)).GetProperty("item").GetProperty("version").GetInt64();
        }

        using (var reopened = await PostMcpAsync(client, token, ToolCallPayload(14, "pegasus_unidentified_reopen", new
        {
            reference = firstReference,
            expectedVersion = resolvedVersion,
            reason = "The registration was wrong.",
            operationKey = "mcp:pre-case-reopen"
        })))
        {
            _ = await ReadStructuredContentAsync(reopened);
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(15, "pegasus_pre_case_image_get", new
        {
            recordKind = "Unidentified",
            recordId = firstItem
        })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal("Open", detail.GetProperty("state").GetString());
            Assert.Single(detail.GetProperty("images").EnumerateArray());
            Assert.False(detail.GetProperty("canPrepare").GetBoolean());
            Assert.Empty(detail.GetProperty("tagOptions").EnumerateArray());
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(16, "pegasus_pre_case_image_get", new
        {
            recordKind = "ImageIntake",
            recordId = imageIntakeId
        })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.True(detail.GetProperty("canPrepare").GetBoolean());
            Assert.NotEmpty(detail.GetProperty("tagOptions").EnumerateArray());
        }

        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(17, "pegasus_pre_case_image_action", Change(
            firstItem, firstAsset, "untag", "mcp:pre-case-reopened-untag", tagId: Overview))))
        {
            Assert.Contains(
                "This record no longer holds the photograph's preparation.",
                await RefusalTextAsync(refused),
                StringComparison.Ordinal);
        }

        await AssertPreparationAsync(mcpFactory, firstAsset, version: 1, rotation: 90, prepared: true, tags: 1);

        using (var untagged = await PostMcpAsync(client, token, ToolCallPayload(18, "pegasus_pre_case_image_action", Change(
            imageIntakeId, firstAsset, "untag", "mcp:pre-case-after-reopen", tagId: Overview, recordKind: "ImageIntake"))))
        {
            var result = await ReadStructuredContentAsync(untagged);
            Assert.Empty(result.GetProperty("tags").EnumerateArray());
        }

        await AssertPreparationAsync(mcpFactory, firstAsset, version: 1, rotation: 90, prepared: true);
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

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_pre_case_image_action", Change(
            itemId, secondAssetId, "tag", "mcp:pre-case-group-tag", tagId: Overview))))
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
            (2, Change(imageIntakeId, assetId, "crop", "mcp:pre-case-past-edge", expectedVersion: 0,
                crop: new { left = 0.9m, top = 0m, width = 0.5m, height = 1m }, recordKind: "ImageIntake"),
                "A crop cannot extend past the right edge of the rotated source."),
            (3, Change(imageIntakeId, assetId, "crop", "mcp:pre-case-tilt", expectedVersion: 0, rotation: 45,
                crop: new { left = 0m, top = 0m, width = 1m, height = 1m }, recordKind: "ImageIntake"),
                "An unrecognized rotation was supplied.")
        })
        {
            using var refused = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_pre_case_image_action", arguments));
            Assert.Contains(refusal, await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        using (var tagged = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_pre_case_image_action", Change(
            imageIntakeId, assetId, "tag", "mcp:pre-case-record-tag", tagId: Overview, recordKind: "ImageIntake"))))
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

        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(7, "pegasus_pre_case_image_action", Change(
            imageIntakeId, assetId, "untag", "mcp:pre-case-record-closed", tagId: Overview, recordKind: "ImageIntake"))))
        {
            Assert.Contains(
                "A terminal Image-initiated Case cannot be changed.",
                await ReadErrorTextAsync(refused),
                StringComparison.Ordinal);
        }
    }

    /// <summary>The arguments of one change to a photograph, on an Unidentified item unless said otherwise.</summary>
    private static object Change(
        Guid recordId,
        Guid intakeAssetId,
        string action,
        string operationKey,
        long? expectedVersion = null,
        int rotation = 0,
        object? crop = null,
        Guid? tagId = null,
        string recordKind = "Unidentified") => new
    {
        recordKind,
        recordId,
        intakeAssetId,
        action,
        expectedVersion,
        rotation,
        crop,
        tagId,
        operationKey
    };

    /// <summary>The refusal as a client reads it: the first content block's text, decoded.</summary>
    private static async Task<string> RefusalTextAsync(HttpResponseMessage response)
    {
        using var document = await ReadJsonRpcAsync(response);
        var result = document.RootElement.GetProperty("result");
        Assert.True(result.TryGetProperty("isError", out var isError) && isError.GetBoolean(), result.ToString());
        return result.GetProperty("content")[0].GetProperty("text").GetString()!;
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

    /// <summary>What is recorded on a photograph, read through Core.</summary>
    private static async Task AssertPreparationAsync(
        WebApplicationFactory<Program> mcpFactory,
        Guid assetId,
        long version,
        int rotation,
        bool prepared,
        int tags = 0)
    {
        await using var scope = mcpFactory.Services.CreateAsyncScope();
        var recorded = await scope.ServiceProvider.GetRequiredService<IGetPreCaseImagePreparations>().ExecuteAsync(
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]), [assetId], CancellationToken.None);
        var preparation = recorded.GetValueOrDefault(assetId) ?? Pegasus.Core.ImageIntake.PreCaseImagePreparation.Original(assetId);
        Assert.Equal(version, preparation.Version);
        Assert.Equal(rotation, (int)preparation.Rotation);
        Assert.Equal(prepared, preparation.IsPrepared);
        Assert.Equal(tags, preparation.Tags.Count);
    }
}
