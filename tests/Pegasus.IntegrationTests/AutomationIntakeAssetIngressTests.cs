using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pegasus.Core.Documents;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Infrastructure.Persistence;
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
    private const string FetchStep = "fetch contentUrl with this bearer token.";

    [Fact]
    public async Task TheActorOpensAReceivedFileAPhotographAndItsPreparedPreview()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        using var mcpFactory = WithAutomationMcp(factory);
        using var staff = IntakeWebDriver.CreateClient(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.IntakeScope);

        // A 640x480 photograph that became an open Unidentified item, so a
        // rotation shows in the preview's shape, and an instruction e-mail
        // carrying its PDF and a photograph of its own.
        var car = MultiFormatFixture.Photograph(9);
        var upload = await IntakeWebDriver.UploadAndProcessAsync(
            mcpFactory, staff, "car.jpg", "image/jpeg", car, Guid.NewGuid().ToString("N"));
        var carReceipt = IntakeWebDriver.ReceiptId(upload);
        var instruction = IntakeTestEvidence.CreateEmail(
            "instruction.eml",
            "Please see the attached instruction.",
            attachments:
            [
                ("instruction.pdf", "application/pdf",
                    IntakeTestEvidence.CreateDefinitiveQdosInstructionDocument(
                        claimantName: "Fixture Claimant", claimNumber: "MCP-RECEIVED-FILE", registration: "AB12 CDE")),
                ("photo.jpg", "image/jpeg", MultiFormatFixture.Photograph(7))
            ]);
        var mailed = await IntakeWebDriver.UploadAndProcessAsync(
            mcpFactory, staff, instruction.FileName, instruction.MediaType, instruction.Content);
        var mailReceipt = IntakeWebDriver.ReceiptId(mailed);

        Guid itemId;
        string itemReference;
        IntakeAssetRecord carAsset;
        IntakeAssetRecord pdfAsset;
        IntakeAssetRecord attachedPhotograph;
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            var queries = scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>();
            var item = Assert.IsType<UnidentifiedItem>(await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>()
                .GetByOriginAsync(UnidentifiedOrigin.Receipt(carReceipt), CancellationToken.None));
            itemId = item.Id;
            itemReference = item.Reference;
            carAsset = IntakeFileIdentity.SourceAsset(
                Assert.IsType<IntakeReceipt>(await queries.GetAsync(carReceipt, CancellationToken.None)))!;
            var files = Assert.IsType<IntakeReceipt>(await queries.GetAsync(mailReceipt, CancellationToken.None)).AssetRecords;
            pdfAsset = Assert.Single(files, file => file.MediaType == "application/pdf");
            attachedPhotograph = Assert.Single(files, file => file.MediaType == "image/jpeg");
        }

        var casesOnly = await RequestTokenAsync(client, AutomationMcp.CasesScope);
        using (var denied = await PostMcpAsync(client, casesOnly, ToolCallPayload(1, "pegasus_received_file_download", new
        {
            receiptId = carReceipt
        })))
        {
            await AssertScopeDeniedAsync(denied, AutomationMcp.IntakeScope);
        }

        // The identifiers the tool takes are the getters': a receipt's files by
        // assetId, and a record's photographs by intakeAssetId.
        Guid receiptFile;
        Guid recordPhotograph;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_intake_get", new { receiptId = mailReceipt })))
        {
            var files = (await ReadStructuredContentAsync(response)).GetProperty("files").EnumerateArray().ToArray();
            receiptFile = Assert.Single(files, file => file.GetProperty("fileName").GetString() == "instruction.pdf").GetProperty("assetId").GetGuid();
            Assert.Equal(pdfAsset.Id, receiptFile);
            Assert.Equal(
                attachedPhotograph.Id,
                Assert.Single(files, file => file.GetProperty("fileName").GetString() == "photo.jpg").GetProperty("assetId").GetGuid());
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_pre_case_image_get", new
        {
            recordKind = "Unidentified",
            recordId = itemId
        })))
        {
            var image = Assert.Single((await ReadStructuredContentAsync(response)).GetProperty("images").EnumerateArray());
            recordPhotograph = image.GetProperty("intakeAssetId").GetGuid();
            Assert.Equal(carAsset.Id, recordPhotograph);
            Assert.Equal(carReceipt, image.GetProperty("receiptId").GetGuid());
        }

        // The receipt's own source: the e-mail is not delivered inline, and its
        // original bytes are where the source route has always put them.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_received_file_download", new
        {
            receiptId = mailReceipt
        })))
        {
            var (_, source) = await ReadToolResultAsync(response);
            Assert.False(source.GetProperty("contentIncluded").GetBoolean());
            Assert.Equal($"/automation/intake-sources/{mailReceipt:D}", source.GetProperty("contentUrl").GetString());
            Assert.Contains(FetchStep, source.GetProperty("notice").GetString(), StringComparison.Ordinal);
        }

        // One retained PDF of that receipt: its page text, with what the PDF says,
        // and the third route for its bytes.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_received_file_download", new
        {
            receiptId = mailReceipt,
            assetId = receiptFile
        })))
        {
            var (content, pdf) = await ReadToolResultAsync(response);
            Assert.Equal(mailReceipt, pdf.GetProperty("receiptId").GetGuid());
            Assert.Equal(pdfAsset.Id, pdf.GetProperty("assetId").GetGuid());
            Assert.False(pdf.GetProperty("preview").GetBoolean());
            Assert.Equal(0, pdf.GetProperty("tileVersion").GetInt64());
            Assert.Equal("instruction.pdf", pdf.GetProperty("fileName").GetString());
            Assert.Equal("application/pdf", pdf.GetProperty("mediaType").GetString());
            Assert.Equal(pdfAsset.ContentLength, pdf.GetProperty("contentLength").GetInt64());
            Assert.Equal(pdfAsset.ContentHash, pdf.GetProperty("sha256").GetString());
            Assert.True(pdf.GetProperty("contentIncluded").GetBoolean());
            Assert.Equal($"/automation/intake-assets/{mailReceipt:D}/{pdfAsset.Id:D}", pdf.GetProperty("contentUrl").GetString());
            var blocks = content.EnumerateArray().ToArray();
            Assert.Contains("instruction.pdf", blocks[0].GetProperty("text").GetString(), StringComparison.Ordinal);
            Assert.All(blocks, block => Assert.Equal("text", block.GetProperty("type").GetString()));
            Assert.Contains(blocks, block => block.GetProperty("text").GetString()!.Contains("Fixture Claimant", StringComparison.Ordinal));
        }

        // One retained photograph of that receipt, unprepared: a JPEG image block
        // beside its summary.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(9, "pegasus_received_file_download", new
        {
            receiptId = mailReceipt,
            assetId = attachedPhotograph.Id
        })))
        {
            var (content, photo) = await ReadToolResultAsync(response);
            var blocks = content.EnumerateArray().ToArray();
            Assert.Contains("photo.jpg", blocks[0].GetProperty("text").GetString(), StringComparison.Ordinal);
            Assert.Single(blocks, block => block.GetProperty("type").GetString() == "image");
            Assert.False(photo.GetProperty("preview").GetBoolean());
            Assert.Equal(attachedPhotograph.ContentHash, photo.GetProperty("sha256").GetString());
            Assert.Equal(attachedPhotograph.ContentLength, photo.GetProperty("contentLength").GetInt64());
            Assert.Equal(
                $"/automation/intake-assets/{mailReceipt:D}/{attachedPhotograph.Id:D}",
                photo.GetProperty("contentUrl").GetString());
        }

        // A preview is of one photograph: never the receipt's source, never another
        // kind of file.
        foreach (var (rpcId, arguments, refusal) in new (int, object, string)[]
        {
            (6, new { receiptId = mailReceipt, preview = true }, "preview takes assetId."),
            (7, new { receiptId = mailReceipt, assetId = pdfAsset.Id, preview = true },
                "preview is for a photograph; the retained file is not an image.")
        })
        {
            using var refused = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_received_file_download", arguments));
            Assert.Contains(refusal, await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        // The photograph's prepared preview: whole at version 0, turned by a
        // quarter-turn at version 1, and whole again after the clear with the
        // version that names the tile back at 0 while the edit version stands at 2.
        var whole = await PreviewShapeAsync(client, token, 20, carReceipt, recordPhotograph);
        Assert.True(whole.Width > whole.Height, "The 640x480 photograph previews landscape.");

        using (var rotated = await PostMcpAsync(client, token, ToolCallPayload(21, "pegasus_pre_case_image_action", new
        {
            recordKind = "Unidentified",
            recordId = itemId,
            intakeAssetId = recordPhotograph,
            action = "crop",
            expectedVersion = 0,
            rotation = 90,
            operationKey = "mcp:received-file-rotate"
        })))
        {
            _ = await ReadStructuredContentAsync(rotated);
        }

        var turned = await PreviewShapeAsync(client, token, 22, carReceipt, recordPhotograph, tileVersion: 1);
        Assert.Equal(whole.Height, turned.Width);
        Assert.Equal(whole.Width, turned.Height);

        using (var cleared = await PostMcpAsync(client, token, ToolCallPayload(23, "pegasus_pre_case_image_action", new
        {
            recordKind = "Unidentified",
            recordId = itemId,
            intakeAssetId = recordPhotograph,
            action = "clear_crop",
            expectedVersion = 1,
            operationKey = "mcp:received-file-clear"
        })))
        {
            _ = await ReadStructuredContentAsync(cleared);
        }

        var afterClear = await PreviewShapeAsync(client, token, 24, carReceipt, recordPhotograph, tileVersion: 0);
        Assert.Equal((whole.Width, whole.Height), (afterClear.Width, afterClear.Height));
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(25, "pegasus_pre_case_image_get", new
        {
            recordKind = "Unidentified",
            recordId = itemId
        })))
        {
            var image = Assert.Single((await ReadStructuredContentAsync(response)).GetProperty("images").EnumerateArray());
            Assert.Equal(2, image.GetProperty("preparationVersion").GetInt64());
        }

        // A budget no rendering fits withholds the preview and says so: no preview
        // came, and the bytes are still where contentUrl says.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(26, "pegasus_received_file_download", new
        {
            receiptId = carReceipt,
            assetId = recordPhotograph,
            preview = true,
            maxInlineBytes = 1
        })))
        {
            var (content, withheld) = await ReadToolResultAsync(response);
            Assert.False(withheld.GetProperty("contentIncluded").GetBoolean());
            Assert.False(withheld.GetProperty("preview").GetBoolean());
            Assert.Equal(0, withheld.GetProperty("tileVersion").GetInt64());
            Assert.Contains(FetchStep, withheld.GetProperty("notice").GetString(), StringComparison.Ordinal);
            Assert.Equal($"\"{carAsset.ContentHash}\"", await EtagAsync(client, token, withheld.GetProperty("contentUrl").GetString()!));
            var block = Assert.Single(content.EnumerateArray());
            Assert.Equal("text", block.GetProperty("type").GetString());
        }

        // A file that is not this receipt's is not found.
        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(8, "pegasus_received_file_download", new
        {
            receiptId = mailReceipt,
            assetId = recordPhotograph
        })))
        {
            Assert.Contains("The retained file was not found.", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        // The third route: the bearer alone, the Intake scope, the original bytes
        // under the file's hash, a range of them, and nothing for a file that is
        // not the receipt's.
        var url = $"/automation/intake-assets/{carReceipt:D}/{carAsset.Id:D}";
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
            Assert.Equal($"\"{carAsset.ContentHash}\"", original.Headers.ETag?.Tag);
            Assert.Equal("image/jpeg", original.Content.Headers.ContentType?.MediaType);
            Assert.Equal(car, await original.Content.ReadAsByteArrayAsync());
        }

        using var rangeRequest = new HttpRequestMessage(HttpMethod.Get, url);
        rangeRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        rangeRequest.Headers.Range = new RangeHeaderValue(0, 3);
        using var range = await client.SendAsync(rangeRequest);
        Assert.Equal(HttpStatusCode.PartialContent, range.StatusCode);
        Assert.Equal($"bytes 0-3/{car.Length}", range.Content.Headers.ContentRange?.ToString());
        Assert.Equal($"\"{carAsset.ContentHash}\"", range.Headers.ETag?.Tag);
        Assert.Equal(car[..4], await range.Content.ReadAsByteArrayAsync());

        using (var unknown = await SendAsync(client, $"/automation/intake-assets/{carReceipt:D}/{Guid.NewGuid():D}", token))
        {
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        }

        using (var elsewhere = await SendAsync(client, $"/automation/intake-assets/{mailReceipt:D}/{carAsset.Id:D}", token))
        {
            Assert.Equal(HttpStatusCode.NotFound, elsewhere.StatusCode);
        }

        // Once Register images has made the item a Vehicle images record, the
        // same photograph is images[].assetId on pegasus_image_intake_get, and the
        // tool takes that path too.
        Guid imageIntakeId;
        using (var registered = await PostMcpAsync(client, token, ToolCallPayload(30, "pegasus_unidentified_action", new
        {
            reference = itemReference,
            action = "register_images",
            reason = "The Actor read the registration from the photograph.",
            vehicleRegistration = "ab12 cde",
            operationKey = "mcp:received-file-register"
        })))
        {
            imageIntakeId = (await ReadStructuredContentAsync(registered)).GetProperty("imageIntakeId").GetGuid();
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(31, "pegasus_image_intake_get", new { imageIntakeId })))
        {
            var image = Assert.Single((await ReadStructuredContentAsync(response)).GetProperty("images").EnumerateArray());
            Assert.Equal(carAsset.Id, image.GetProperty("assetId").GetGuid());
            Assert.Equal(carReceipt, image.GetProperty("receiptId").GetGuid());
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(32, "pegasus_received_file_download", new
        {
            receiptId = carReceipt,
            assetId = carAsset.Id
        })))
        {
            var (content, photo) = await ReadToolResultAsync(response);
            Assert.False(photo.GetProperty("preview").GetBoolean());
            Assert.Single(content.EnumerateArray(), block => block.GetProperty("type").GetString() == "image");
        }
    }

    /// <summary>
    /// A photograph whose preview did not render is served whole as its
    /// original, read once: the result says no preview came, at tileVersion 0.
    /// </summary>
    [Fact]
    public async Task APhotographWhosePreviewDidNotRenderIsServedWholeOnce()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        using var host = WithAutomationMcp(factory);
        using var staff = IntakeWebDriver.CreateClient(host);
        var car = MultiFormatFixture.Photograph(11);
        var upload = await IntakeWebDriver.UploadAndProcessAsync(
            host, staff, "car.jpg", "image/jpeg", car, Guid.NewGuid().ToString("N"));
        var receiptId = IntakeWebDriver.ReceiptId(upload);
        Guid assetId;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var queries = scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>();
            assetId = IntakeFileIdentity.SourceAsset(
                Assert.IsType<IntakeReceipt>(await queries.GetAsync(receiptId, CancellationToken.None)))!.Id;
        }

        var reads = new CountingDownload();
        using var client = host.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IRenderImageThumbnail>();
            services.AddSingleton<IRenderImageThumbnail>(new NullThumbnailRenderer());
            services.RemoveAll<IDownloadIntakeAsset>();
            services.AddScoped<DownloadIntakeAsset>();
            services.AddScoped<IDownloadIntakeAsset>(provider => reads.With(provider.GetRequiredService<DownloadIntakeAsset>()));
        })).CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.IntakeScope);

        using var response = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_received_file_download", new
        {
            receiptId,
            assetId,
            preview = true
        }));
        var (content, result) = await ReadToolResultAsync(response);
        Assert.False(result.GetProperty("preview").GetBoolean());
        Assert.Equal(0, result.GetProperty("tileVersion").GetInt64());
        Assert.True(result.GetProperty("contentIncluded").GetBoolean());
        var blocks = content.EnumerateArray().ToArray();
        Assert.Contains("car.jpg", blocks[0].GetProperty("text").GetString(), StringComparison.Ordinal);
        Assert.Single(blocks, block => block.GetProperty("type").GetString() == "image");
        Assert.Equal(1, reads.Count);
    }

    /// <summary>
    /// The custody bound is decided on the file's recorded identity before any
    /// byte is read, a preview included: a photograph recorded over ten
    /// megabytes is metadata only, and nothing reads it.
    /// </summary>
    [Fact]
    public async Task AnOversizedPhotographIsMetadataOnlyAndNoByteIsRead()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        using var host = WithAutomationMcp(factory);
        using var staff = IntakeWebDriver.CreateClient(host);
        var upload = await IntakeWebDriver.UploadAndProcessAsync(
            host, staff, "vehicle.png", "image/png",
            Convert.FromBase64String(MultiFormatFixture.TinyPngBase64), Guid.NewGuid().ToString("N"));
        var receiptId = IntakeWebDriver.ReceiptId(upload);
        Guid assetId;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var queries = scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>();
            assetId = IntakeFileIdentity.SourceAsset(
                Assert.IsType<IntakeReceipt>(await queries.GetAsync(receiptId, CancellationToken.None)))!.Id;

            // The record says twelve megabytes; the bytes are not touched to learn it.
            await using var context = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE IntakeAssets SET ContentLength = {12L * 1024 * 1024} WHERE Id = {assetId}");
        }

        var reads = new RefusingDownload();
        using var client = host.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IDownloadIntakeAsset>();
            services.AddSingleton<IDownloadIntakeAsset>(reads);
        })).CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.IntakeScope);

        foreach (var (rpcId, preview) in new[] { (1, true), (2, false) })
        {
            using var response = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_received_file_download", new
            {
                receiptId,
                assetId,
                preview
            }));
            var (content, result) = await ReadToolResultAsync(response);
            Assert.False(result.GetProperty("contentIncluded").GetBoolean());
            Assert.False(result.GetProperty("preview").GetBoolean());
            Assert.Equal(0, result.GetProperty("tileVersion").GetInt64());
            Assert.Equal(12L * 1024 * 1024, result.GetProperty("contentLength").GetInt64());
            Assert.Equal($"/automation/intake-assets/{receiptId:D}/{assetId:D}", result.GetProperty("contentUrl").GetString());
            Assert.Contains(FetchStep, result.GetProperty("notice").GetString(), StringComparison.Ordinal);
            Assert.Single(content.EnumerateArray());
        }

        Assert.Equal(0, reads.Reads);
    }

    /// <summary>The prepared preview as an image block, and the shape its caption states.</summary>
    private static async Task<(int Width, int Height)> PreviewShapeAsync(
        HttpClient client,
        string token,
        int rpcId,
        Guid receiptId,
        Guid assetId,
        long tileVersion = 0)
    {
        using var response = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_received_file_download", new
        {
            receiptId,
            assetId,
            preview = true
        }));
        var (content, preview) = await ReadToolResultAsync(response);
        Assert.True(preview.GetProperty("preview").GetBoolean());
        Assert.Equal(tileVersion, preview.GetProperty("tileVersion").GetInt64());
        Assert.True(preview.GetProperty("contentIncluded").GetBoolean());
        var blocks = content.EnumerateArray().ToArray();
        var image = Assert.Single(blocks, block => block.GetProperty("type").GetString() == "image");
        Assert.Equal("image/jpeg", image.GetProperty("mimeType").GetString());
        var shape = Regex.Match(blocks[0].GetProperty("text").GetString()!, @"Shown at (\d+)x(\d+)");
        Assert.True(shape.Success, blocks[0].GetProperty("text").GetString());
        return (int.Parse(shape.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture),
            int.Parse(shape.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>A renderer that makes no tile, as an image it cannot decode gets none.</summary>
    private sealed class NullThumbnailRenderer : IRenderImageThumbnail
    {
        public Task<byte[]?> RenderAsync(
            ReadOnlyMemory<byte> content,
            CaseAssetRotation rotation,
            CaseAssetCrop crop,
            CancellationToken cancellationToken) => Task.FromResult<byte[]?>(null);
    }

    /// <summary>The real read of a file's bytes, counted.</summary>
    private sealed class CountingDownload
    {
        public int Count { get; private set; }

        public IDownloadIntakeAsset With(IDownloadIntakeAsset inner) => new Counted(this, inner);

        private sealed class Counted(CountingDownload owner, IDownloadIntakeAsset inner) : IDownloadIntakeAsset
        {
            public async Task<IntakeSourceDownload?> ExecuteAsync(
                DownloadIntakeAssetQuery query,
                CancellationToken cancellationToken = default)
            {
                owner.Count++;
                return await inner.ExecuteAsync(query, cancellationToken);
            }
        }
    }

    private static async Task<string?> EtagAsync(HttpClient client, string token, string url)
    {
        using var response = await SendAsync(client, url, token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return response.Headers.ETag?.Tag;
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string url, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await client.SendAsync(request);
    }

    /// <summary>Stands where the file's bytes are read: any read is a failure.</summary>
    private sealed class RefusingDownload : IDownloadIntakeAsset
    {
        public int Reads { get; private set; }

        public Task<IntakeSourceDownload?> ExecuteAsync(
            DownloadIntakeAssetQuery query,
            CancellationToken cancellationToken = default)
        {
            Reads++;
            throw new InvalidOperationException("The file's bytes were read for a file that is metadata only.");
        }
    }
}
