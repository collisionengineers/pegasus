using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Web.Mcp;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Caller evidence for one received file through the Automation MCP: the
/// receipt's own source, a single retained file, a photograph's prepared
/// preview, and the original-bytes route a single file's
/// <c>contentUrl</c> names, under <c>automation.intake</c>.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class AutomationIntakeAssetIngressTests
{
    private static readonly byte[] Photograph = MultiFormatFixture.Photograph(7);

    [Fact]
    public async Task TheActorOpensAReceivedFileAPhotographAndItsPreparedPreview()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        using var mcpFactory = WithAutomationMcp(factory);
        using var staff = IntakeWebDriver.CreateClient(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.IntakeScope);

        // A photograph that became an open Unidentified item, and an instruction
        // e-mail carrying its PDF and a photograph of its own.
        var png = Convert.FromBase64String(MultiFormatFixture.TinyPngBase64);
        var upload = await IntakeWebDriver.UploadAndProcessAsync(
            mcpFactory, staff, "vehicle.png", "image/png", png, Guid.NewGuid().ToString("N"));
        var photographReceipt = IntakeWebDriver.ReceiptId(upload);
        var instruction = IntakeTestEvidence.CreateEmail(
            "instruction.eml",
            "Please see the attached instruction.",
            attachments:
            [
                ("instruction.pdf", "application/pdf",
                    IntakeTestEvidence.CreateDefinitiveQdosInstructionDocument(
                        claimantName: "Fixture Claimant", claimNumber: "MCP-RECEIVED-FILE", registration: "AB12 CDE")),
                ("photo.jpg", "image/jpeg", Photograph)
            ]);
        var mailed = await IntakeWebDriver.UploadAndProcessAsync(
            mcpFactory, staff, instruction.FileName, instruction.MediaType, instruction.Content);
        var mailReceipt = IntakeWebDriver.ReceiptId(mailed);

        Guid itemId;
        IntakeAssetRecord photographAsset;
        IntakeAssetRecord pdfAsset;
        IntakeAssetRecord attachedPhotograph;
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            var queries = scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>();
            itemId = Assert.IsType<UnidentifiedItem>(await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>()
                .GetByOriginAsync(UnidentifiedOrigin.Receipt(photographReceipt), CancellationToken.None)).Id;
            photographAsset = IntakeFileIdentity.SourceAsset(
                Assert.IsType<IntakeReceipt>(await queries.GetAsync(photographReceipt, CancellationToken.None)))!;
            var files = Assert.IsType<IntakeReceipt>(await queries.GetAsync(mailReceipt, CancellationToken.None)).AssetRecords;
            pdfAsset = Assert.Single(files, file => file.MediaType == "application/pdf");
            attachedPhotograph = Assert.Single(files, file => file.MediaType == "image/jpeg");
        }

        var casesOnly = await RequestTokenAsync(client, AutomationMcp.CasesScope);
        using (var denied = await PostMcpAsync(client, casesOnly, ToolCallPayload(1, "pegasus_received_file_download", new
        {
            receiptId = photographReceipt
        })))
        {
            await AssertScopeDeniedAsync(denied, AutomationMcp.IntakeScope);
        }

        // The receipt's own source: the e-mail is not delivered inline, and its
        // original bytes are where the source route has always put them.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_received_file_download", new
        {
            receiptId = mailReceipt
        })))
        {
            var (_, source) = await ReadToolResultAsync(response);
            Assert.False(source.GetProperty("contentIncluded").GetBoolean());
            Assert.Equal($"/automation/intake-sources/{mailReceipt:D}", source.GetProperty("contentUrl").GetString());
            Assert.Contains("fetch contentUrl with this bearer token.", source.GetProperty("notice").GetString(), StringComparison.Ordinal);
        }

        // One retained PDF of that receipt: its page text, and the third route for its bytes.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_received_file_download", new
        {
            receiptId = mailReceipt,
            assetId = pdfAsset.Id
        })))
        {
            var (content, pdf) = await ReadToolResultAsync(response);
            Assert.Equal(mailReceipt, pdf.GetProperty("receiptId").GetGuid());
            Assert.Equal(pdfAsset.Id, pdf.GetProperty("assetId").GetGuid());
            Assert.False(pdf.GetProperty("preview").GetBoolean());
            Assert.Equal(0, pdf.GetProperty("preparationVersion").GetInt64());
            Assert.Equal("instruction.pdf", pdf.GetProperty("fileName").GetString());
            Assert.Equal("application/pdf", pdf.GetProperty("mediaType").GetString());
            Assert.Equal(pdfAsset.ContentLength, pdf.GetProperty("contentLength").GetInt64());
            Assert.Equal(pdfAsset.ContentHash, pdf.GetProperty("sha256").GetString());
            Assert.True(pdf.GetProperty("contentIncluded").GetBoolean());
            Assert.Equal($"/automation/intake-assets/{mailReceipt:D}/{pdfAsset.Id:D}", pdf.GetProperty("contentUrl").GetString());
            var blocks = content.EnumerateArray().ToArray();
            Assert.Contains(blocks[0].GetProperty("text").GetString(), "instruction.pdf", StringComparison.Ordinal);
            Assert.All(blocks, block => Assert.Equal("text", block.GetProperty("type").GetString()));
        }

        // One retained photograph of that receipt: a JPEG image block beside its summary.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_received_file_download", new
        {
            receiptId = mailReceipt,
            assetId = attachedPhotograph.Id
        })))
        {
            var (content, image) = await ReadToolResultAsync(response);
            AssertImageBlock(content, "photo.jpg");
            Assert.Equal("photo.jpg", image.GetProperty("fileName").GetString());
            Assert.Equal(attachedPhotograph.ContentHash, image.GetProperty("sha256").GetString());
            Assert.Equal(attachedPhotograph.ContentLength, image.GetProperty("contentLength").GetInt64());
            Assert.True(image.GetProperty("contentIncluded").GetBoolean());
            Assert.Equal(
                $"/automation/intake-assets/{mailReceipt:D}/{attachedPhotograph.Id:D}",
                image.GetProperty("contentUrl").GetString());
        }

        // A budget no rendering fits withholds the content and still says where the bytes are.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_received_file_download", new
        {
            receiptId = mailReceipt,
            assetId = attachedPhotograph.Id,
            maxInlineBytes = 1
        })))
        {
            var (content, withheld) = await ReadToolResultAsync(response);
            Assert.False(withheld.GetProperty("contentIncluded").GetBoolean());
            Assert.Contains("fetch contentUrl with this bearer token.", withheld.GetProperty("notice").GetString(), StringComparison.Ordinal);
            var block = Assert.Single(content.EnumerateArray());
            Assert.Equal("text", block.GetProperty("type").GetString());
        }

        // A photograph nobody has prepared previews whole, at preparation version 0; a
        // rotation recorded on it is drawn by the next preview, at version 1.
        foreach (var (rpcId, version) in new long[] { 0, 1 })
        {
            if (version == 1)
            {
                using var cropped = await PostMcpAsync(client, token, ToolCallPayload(10, "pegasus_pre_case_image_action", new
                {
                    recordKind = "Unidentified",
                    recordId = itemId,
                    intakeAssetId = photographAsset.Id,
                    action = "crop",
                    expectedVersion = 0,
                    rotation = 90,
                    operationKey = "mcp:received-file-rotate"
                }));
                _ = await ReadStructuredContentAsync(cropped);
            }

            using var response = await PostMcpAsync(client, token, ToolCallPayload(6 + (int)version, "pegasus_received_file_download", new
            {
                receiptId = photographReceipt,
                assetId = photographAsset.Id,
                preview = true
            }));
            var (content, preview) = await ReadToolResultAsync(response);
            AssertImageBlock(content, "vehicle.png");
            Assert.True(preview.GetProperty("preview").GetBoolean());
            Assert.Equal(version, preview.GetProperty("preparationVersion").GetInt64());
            Assert.Equal(photographAsset.ContentHash, preview.GetProperty("sha256").GetString());
            Assert.Equal(
                $"/automation/intake-assets/{photographReceipt:D}/{photographAsset.Id:D}",
                preview.GetProperty("contentUrl").GetString());
        }

        // A file that is not this receipt's is not found.
        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(8, "pegasus_received_file_download", new
        {
            receiptId = mailReceipt,
            assetId = photographAsset.Id
        })))
        {
            Assert.Contains("The retained file was not found.", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        // The third route: the bearer alone, the Intake scope, the original bytes
        // under the file's hash, and nothing for a file that is not the receipt's.
        var url = $"/automation/intake-assets/{photographReceipt:D}/{photographAsset.Id:D}";
        using (var unauthenticated = await client.GetAsync(url))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
            Assert.Contains(
                "resource_metadata=",
                string.Join(" ", unauthenticated.Headers.WwwAuthenticate.Select(value => value.ToString())),
                StringComparison.Ordinal);
        }

        var mailOnly = await RequestTokenAsync(client, AutomationMcp.MailScope);
        using (var wrongScope = await SendAsync(client, url, mailOnly))
        {
            Assert.Equal(HttpStatusCode.Forbidden, wrongScope.StatusCode);
        }

        using (var original = await SendAsync(client, url, token))
        {
            Assert.Equal(HttpStatusCode.OK, original.StatusCode);
            Assert.Equal($"\"{photographAsset.ContentHash}\"", original.Headers.ETag?.Tag);
            Assert.Equal("image/png", original.Content.Headers.ContentType?.MediaType);
            Assert.Equal(png, await original.Content.ReadAsByteArrayAsync());
        }

        using (var unknown = await SendAsync(client, $"/automation/intake-assets/{photographReceipt:D}/{Guid.NewGuid():D}", token))
        {
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        }

        using (var elsewhere = await SendAsync(client, $"/automation/intake-assets/{mailReceipt:D}/{photographAsset.Id:D}", token))
        {
            Assert.Equal(HttpStatusCode.NotFound, elsewhere.StatusCode);
        }
    }

    private static void AssertImageBlock(JsonElement content, string fileName)
    {
        var blocks = content.EnumerateArray().ToArray();
        Assert.Contains(blocks[0].GetProperty("text").GetString(), fileName, StringComparison.Ordinal);
        var image = Assert.Single(blocks, block => block.GetProperty("type").GetString() == "image");
        Assert.Equal("image/jpeg", image.GetProperty("mimeType").GetString());
        Assert.False(string.IsNullOrWhiteSpace(image.GetProperty("data").GetString()));
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string url, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await client.SendAsync(request);
    }
}
