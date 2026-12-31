using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Custody;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.ThirdPartyReports;
using Pegasus.Core.Workflow;
using Pegasus.Core.WhatsApp;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Authentication;
using SkiaSharp;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace Pegasus.IntegrationTests;

public sealed class ImageIntakeWebTests
{
    private static readonly string[] ProtectedRecordActions = ["AddNote", "WhatsAppTab"];

    [Theory]
    [InlineData("VehicleImages")]
    [InlineData("Unidentified")]
    public async Task ARecordNoteNeedsAntiforgeryAndBothNoteAndChatRequireCasework(string page)
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var client = IntakeWebDriver.CreateClient(factory);
        var address = $"/{page}/{Guid.NewGuid():D}";
        foreach (var action in ProtectedRecordActions)
        {
            var method = action == "AddNote" ? HttpMethod.Post : HttpMethod.Get;
            var route = $"{address}?handler={action}";
            using var anonymousRequest = new HttpRequestMessage(method, route);
            anonymousRequest.Headers.Add("X-Test-Anonymous", "1");
            using var anonymous = await client.SendAsync(anonymousRequest);
            Assert.Equal(HttpStatusCode.Redirect, anonymous.StatusCode);
            Assert.Contains("/Account/SignIn", anonymous.Headers.Location!.OriginalString, StringComparison.Ordinal);
            using var rolelessRequest = new HttpRequestMessage(method, route);
            rolelessRequest.Headers.Add("X-Test-Roleless", "1");
            using var roleless = await client.SendAsync(rolelessRequest);
            Assert.Equal(HttpStatusCode.Forbidden, roleless.StatusCode);
        }

        using var missing = await client.PostAsync(address + "?handler=AddNote",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["note"] = "This must not be saved.", ["operationKey"] = Guid.NewGuid().ToString("N")
            }));
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
    }

    [Fact]
    public async Task StaffRegistersAnImageOnlyReceiptAndFindsItEverywhere()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var upload = await IntakeWebDriver.UploadAndProcessAsync(
            factory,
            client,
            "vehicle.png",
            "image/png",
            Convert.FromBase64String(MultiFormatFixture.TinyPngBase64),
            Guid.NewGuid().ToString("N"));
        var receiptId = IntakeWebDriver.ReceiptId(upload);

        // The received-file page is gone (received file D2): Register images
        // lives on the Unidentified record the image-only receipt raised.
        var unidentifiedId = await OpenUnidentifiedIdAsync(factory, receiptId);
        var (editToken, detailsBefore) = await RecordEditTestDriver.PressEditAsync(client, $"/Unidentified/{unidentifiedId:D}");
        Assert.Contains("Register images", detailsBefore);
        Assert.Contains("No readable registration", detailsBefore);

        var token = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var registerResponse = await client.PostAsync(
            $"/Unidentified/{unidentifiedId:D}?handler=RegisterImages",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
                ["operationKey"] = Guid.NewGuid().ToString("N"),
                ["editLeaseToken"] = editToken,
                ["vehicleRegistration"] = "ab12 cde",
                ["reason"] = "Staff read the registration from the retained image."
            }));
        Assert.Equal(HttpStatusCode.Redirect, registerResponse.StatusCode);

        var detailsAfter = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{unidentifiedId:D}");
        Assert.DoesNotContain("handler=RegisterImages", detailsAfter, StringComparison.Ordinal);

        await using var receiptScope = factory.Services.CreateAsyncScope();
        var receipt = await receiptScope.ServiceProvider
            .GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(receiptId, CancellationToken.None);
        Assert.NotNull(receipt);
        Assert.Equal(IntakeDecision.ImageIntakeRegistered, receipt.Decision);
        Assert.Equal("vehicle.png", receipt.SourceFileName);

        var indexByReference = await IntakeWebDriver.GetHtmlAsync(client, "/Search?query=AB12CDE-01&kind=images");
        Assert.Contains("AB12CDE-01", indexByReference);
        var indexByVrm = await IntakeWebDriver.GetHtmlAsync(client, "/Search?registration=AB12CDE&kind=images");
        Assert.Contains("AB12CDE-01", indexByVrm);

        var caseSearch = await IntakeWebDriver.GetHtmlAsync(client, "/Search?query=AB12CDE-01");
        Assert.Contains("AB12CDE-01", caseSearch);
        var caseSearchImagesOnly = await IntakeWebDriver.GetHtmlAsync(client, "/Search?kind=images");
        Assert.Contains("AB12CDE-01", caseSearchImagesOnly);

        await using var scope = factory.Services.CreateAsyncScope();
        var detail = await scope.ServiceProvider
            .GetRequiredService<IImageIntakeQueries>()
            .GetByOriginReceiptAsync(receiptId, CancellationToken.None);
        var imageIntakePage = await IntakeWebDriver.GetHtmlAsync(client, $"/VehicleImages/{detail!.Record.Id:D}");
        Assert.Contains("AB12CDE-01", imageIntakePage);
        Assert.Contains("Awaiting instruction", imageIntakePage);
        Assert.Equal($"/Cases?tab=unassigned&selected={detail.Record.Id:D}", BackToCasesHref(imageIntakePage));
        // The attach decision lives on the Cases list; the original file opens
        // through the kept source route.
        Assert.Contains($"href=\"/Cases?tab=unassigned&amp;selected={detail.Record.Id:D}\" data-image-action=\"add-to-case\"", imageIntakePage, StringComparison.Ordinal);
        Assert.Contains($"href=\"/Received/{receiptId:D}/Source\"", imageIntakePage, StringComparison.Ordinal);
        Assert.DoesNotContain("View received item", imageIntakePage, StringComparison.Ordinal);
        Assert.DoesNotContain("Open in Box", imageIntakePage, StringComparison.Ordinal);
        // This receipt never opened a Triage, so the record has nothing to link to.
        Assert.DoesNotContain("Open Triage", imageIntakePage, StringComparison.Ordinal);
        Assert.DoesNotContain("data-record-kind", imageIntakePage, StringComparison.Ordinal);
    }

    /// <summary>
    /// A record whose photographs came from a WhatsApp chat shows its Image
    /// Source and suggested Principal, read from the chat's messages and never
    /// stored. A record from another channel shows neither and reads no
    /// WhatsApp table, even where the reader is configured.
    /// </summary>
    [Fact]
    public async Task AWhatsAppRecordShowsItsImageSourceAndSuggestedPrincipalAndAnotherChannelReadsNoChat()
    {
        const string chatJid = "447700900123@s.whatsapp.net";
        var at = new DateTimeOffset(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
        var counter = new SqlStatementCounter();
        using var baseFactory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine(), commandInterceptor: counter);
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.UseSetting("WhatsApp:Readers:office1:Token", "test-image-source-token"));
        using var client = IntakeWebDriver.CreateClient(factory);
        var upload = await IntakeWebDriver.UploadAndProcessAsync(
            factory, client, "vehicle.png", "image/png",
            Convert.FromBase64String(MultiFormatFixture.TinyPngBase64), Guid.NewGuid().ToString("N"));
        var receiptId = IntakeWebDriver.ReceiptId(upload);
        var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
        Guid recordId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            var origin = await services.GetRequiredService<IImageIntakeOriginResolver>()
                .ResolveOriginAsync(receiptId, CancellationToken.None);
            await services.GetRequiredService<IRegisterImageIntake>().ExecuteAsync(
                new(origin!, "AB12CDE", actor, "image-source-register", "Staff read the registration from the retained image."),
                CancellationToken.None);
            recordId = (await services.GetRequiredService<IImageIntakeQueries>()
                .GetByOriginReceiptAsync(receiptId, CancellationToken.None))!.Record.Id;
        }

        // The chat the photographs came from, confirmed to the QDOS Principal's organisation;
        // the receipt carries the first message's group token, as production names it.
        string memberToken;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IWhatsAppStore>().ApplyBatchAsync("default",
                new(
                    Guid.NewGuid(), false, at,
                    new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 1, 0, 0, 0, null, false, at, 1),
                    null,
                    [new WhatsAppChatInput(chatJid, "Oakwood Repairs", false, null, null, null, null, null, false, at, 0, 0, null, false, false)],
                    null,
                    [Message("m-source", chatJid, at, "Sam")],
                    null, null, null),
                WhatsAppOwnNumbers.None,
                at,
                CancellationToken.None);
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using (var context = await dbFactory.CreateDbContextAsync())
            {
                memberToken = WhatsAppBurstIntake.GroupToken(await context.Set<RetainedWhatsAppMessageEntity>()
                    .Where(message => message.ProviderMessageId == "m-source")
                    .Select(message => message.Id)
                    .SingleAsync());
                await context.Database.ExecuteSqlAsync(
                    $"UPDATE RetainedWhatsAppMessages SET MediaBurstKey = {memberToken} WHERE ProviderMessageId = 'm-source'");
                var chat = await context.Set<WhatsAppChatEntity>().AsNoTracking().SingleAsync(item => item.ChatJid == chatJid);
                var qdos = await SeededPrincipals.QdosAsync(context);
                context.Add(new WhatsAppChatContactLinkEntity
                {
                    Id = Guid.NewGuid(), ChatId = chat.Id, OrganizationId = qdos.OrganizationId,
                    State = WhatsAppLinkStates.Confirmed, EvidenceKind = WhatsAppLinkEvidence.Staff,
                    CreatedAtUtc = at, OperationKey = "image-source-" + receiptId.ToString("N"), Version = 1
                });
                await context.SaveChangesAsync();
            }
        }

        // The record still came by upload: neither row is drawn and no chat is read.
        counter.Reset();
        var uploaded = await IntakeWebDriver.GetHtmlAsync(client, $"/VehicleImages/{recordId:D}");
        Assert.Contains("AB12CDE-01", uploaded);
        Assert.DoesNotContain("Image Source", uploaded, StringComparison.Ordinal);
        Assert.DoesNotContain("Suggested Principal", uploaded, StringComparison.Ordinal);
        Assert.Equal(0, counter.CountContaining("[RetainedWhatsAppMessages]"));

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            await context.Database.ExecuteSqlAsync(
                $"UPDATE IntakeReceipts SET SourceChannel = N'whatsapp', ExternalReceiptToken = {memberToken} WHERE Id = {receiptId}");
            await context.Database.ExecuteSqlAsync(
                $"UPDATE ImageIntakes SET SourceChannel = N'whatsapp', ExternalReceiptToken = {memberToken} WHERE Id = {recordId}");
        }

        var page = await IntakeWebDriver.GetHtmlAsync(client, $"/VehicleImages/{recordId:D}");
        Assert.Contains("<dt>Image Source</dt>", page, StringComparison.Ordinal);
        Assert.Contains("data-image-source=\"contact\"", page, StringComparison.Ordinal);
        Assert.Contains("data-image-suggested-principal=\"QDOS\"", page, StringComparison.Ordinal);
        Assert.Contains("data-image-suggested-principal=\"QDOS\">QDOS</dd>", page, StringComparison.Ordinal);
        Assert.Contains("data-case-whatsapp-host", page, StringComparison.Ordinal);
        var feed = await IntakeWebDriver.GetHtmlAsync(client, $"/VehicleImages/{recordId:D}?handler=WhatsAppTab");
        Assert.Contains("data-case-wa-msg=", feed, StringComparison.Ordinal);
        Assert.Contains("Oakwood Repairs", feed, StringComparison.Ordinal);
        Assert.DoesNotContain("data-case-wa-unlink", feed, StringComparison.Ordinal);
        Assert.Contains("Oakwood Repairs · Sam", page, StringComparison.Ordinal);
        Assert.DoesNotContain("No confirmed contact", page, StringComparison.Ordinal);

        // The same receipt with the bridge unavailable, or its anchor now
        // revoked, has no readable count. Neither means a known zero.
        using var disabled = IntakeWebDriver.CreateClient(baseFactory);
        var withoutChannel = await IntakeWebDriver.GetHtmlAsync(disabled, $"/VehicleImages/{recordId:D}");
        Assert.Contains("WhatsApp messages could not be loaded.", withoutChannel, StringComparison.Ordinal);
        Assert.DoesNotContain("Correspondence · 0", withoutChannel, StringComparison.Ordinal);
        await using var db = await (await baseFactory.DatabaseAsync).CreateContextAsync();
        await db.Set<RetainedWhatsAppMessageEntity>().Where(message => message.ProviderMessageId == "m-source")
            .ExecuteUpdateAsync(update => update.SetProperty(message => message.RevokedAtUtc, at.AddMinutes(1)));
        var withoutAnchor = await IntakeWebDriver.GetHtmlAsync(client, $"/VehicleImages/{recordId:D}");
        Assert.Contains("WhatsApp messages could not be loaded.", withoutAnchor, StringComparison.Ordinal);
        Assert.DoesNotContain("Correspondence · 0", withoutAnchor, StringComparison.Ordinal);
    }

    /// <summary>
    /// With the reader configured and real WhatsApp rows behind each record,
    /// the Vehicle images page reads the chat the same number of times for a
    /// six-image record as for a three-image one: the source is read once by
    /// the origin receipt's token, never once per image, and both pages draw it.
    /// </summary>
    [Fact]
    public async Task TheVehicleImagesPageReadsTheChatAsOftenForSixImagesAsForThree()
    {
        const string chatJid = "447700900133@s.whatsapp.net";
        var at = new DateTimeOffset(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
        var counter = new SqlStatementCounter();
        using var baseFactory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine(), commandInterceptor: counter);
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.UseSetting("WhatsApp:Readers:office1:Token", "test-image-source-count-token"));
        using var client = IntakeWebDriver.CreateClient(factory);
        var three = await RegisterGroupAsync(factory, client, 3, "ef56 gha");
        var six = await RegisterGroupAsync(factory, client, 6, "gh78 ijk");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            var dbFactory = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await services.GetRequiredService<IWhatsAppStore>().ApplyBatchAsync("default",
                new(
                    Guid.NewGuid(), false, at,
                    new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 1, 0, 0, 0, null, false, at, 1),
                    null,
                    [new WhatsAppChatInput(chatJid, "Oakwood Repairs", false, null, null, null, null, null, false, at, 0, 0, null, false, false)],
                    null,
                    [Message("m-three", chatJid, at, "Sam"), Message("m-six", chatJid, at, "Pat")],
                    null, null, null),
                WhatsAppOwnNumbers.None,
                at,
                CancellationToken.None);
            await using (var context = await dbFactory.CreateDbContextAsync())
            {
                // Each record carries its first message's group token, as production names it.
                var firstIds = (await context.Set<RetainedWhatsAppMessageEntity>()
                        .Where(message => message.ProviderMessageId == "m-three" || message.ProviderMessageId == "m-six")
                        .Select(message => new { message.ProviderMessageId, message.Id })
                        .ToListAsync(CancellationToken.None))
                    .ToDictionary(message => message.ProviderMessageId!, message => message.Id);
                var threeToken = WhatsAppBurstIntake.GroupToken(firstIds["m-three"]);
                var sixToken = WhatsAppBurstIntake.GroupToken(firstIds["m-six"]);
                foreach (var (recordId, token) in new[] { (three, threeToken), (six, sixToken) })
                {
                    await context.Database.ExecuteSqlAsync(
                        $"UPDATE IntakeReceipts SET SourceChannel = N'whatsapp', ExternalReceiptToken = {token} WHERE Id = (SELECT OriginReceiptId FROM ImageIntakes WHERE Id = {recordId})");
                    await context.Database.ExecuteSqlAsync(
                        $"UPDATE ImageIntakes SET SourceChannel = N'whatsapp', ExternalReceiptToken = {token} WHERE Id = {recordId}");
                }

                await context.Database.ExecuteSqlAsync(
                    $"UPDATE RetainedWhatsAppMessages SET MediaBurstKey = {threeToken} WHERE ProviderMessageId = 'm-three'");
                await context.Database.ExecuteSqlAsync(
                    $"UPDATE RetainedWhatsAppMessages SET MediaBurstKey = {sixToken} WHERE ProviderMessageId = 'm-six'");
                var chat = await context.Set<WhatsAppChatEntity>().AsNoTracking().SingleAsync(item => item.ChatJid == chatJid);
                var qdos = await SeededPrincipals.QdosAsync(context);
                context.Add(new WhatsAppChatContactLinkEntity
                {
                    Id = Guid.NewGuid(), ChatId = chat.Id, OrganizationId = qdos.OrganizationId,
                    State = WhatsAppLinkStates.Confirmed, EvidenceKind = WhatsAppLinkEvidence.Staff,
                    CreatedAtUtc = at, OperationKey = "image-source-count", Version = 1
                });
                await context.SaveChangesAsync();
            }
        }

        counter.Reset();
        var threePage = await IntakeWebDriver.GetHtmlAsync(client, $"/VehicleImages/{three:D}");
        var threeChats = counter.CountContaining("[RetainedWhatsAppMessages]");
        var threeLinks = counter.CountContaining("[WhatsAppChatContactLinks]");
        counter.Reset();
        var sixPage = await IntakeWebDriver.GetHtmlAsync(client, $"/VehicleImages/{six:D}");

        Assert.Contains("Oakwood Repairs · Sam", threePage, StringComparison.Ordinal);
        Assert.Contains("Oakwood Repairs · Pat", sixPage, StringComparison.Ordinal);
        Assert.Contains("data-image-suggested-principal=\"QDOS\"", sixPage, StringComparison.Ordinal);
        Assert.True(threeChats > 0, "The three-image page read no chat.");
        Assert.Equal(threeChats, counter.CountContaining("[RetainedWhatsAppMessages]"));
        Assert.True(threeLinks > 0, "The three-image page read no contact link.");
        Assert.Equal(threeLinks, counter.CountContaining("[WhatsAppChatContactLinks]"));
    }

    /// <summary>A multi-file upload no registration was read from: its Unidentified item.</summary>
    private static async Task<Guid> UploadUnreadGroupAsync(
        WebApplicationFactory<Program> factory, HttpClient client, int imageCount)
    {
        var form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var upload = await IntakeWebDriver.PostUploadManyAsync(
            client,
            form.AntiforgeryToken,
            form.ExternalReceiptToken,
            [.. Enumerable.Range(1, imageCount).Select(index => ($"shot-{index}.png", "image/png", Convert.FromBase64String(MultiFormatFixture.TinyPngBase64)))]);
        Assert.Equal(HttpStatusCode.Redirect, upload.StatusCode);
        var groupId = Guid.Parse(upload.Location!.OriginalString.Split('/').Last());
        await IntakeWebDriver.ProcessQueuedAsync(factory, upload);
        await using var scope = factory.Services.CreateAsyncScope();
        await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(scope.ServiceProvider);
        var item = await scope.ServiceProvider
            .GetRequiredService<Pegasus.Core.Intake.Unidentified.IUnidentifiedStore>()
            .GetByOriginAsync(
                Pegasus.Core.Intake.Unidentified.UnidentifiedOrigin.SubmissionGroup(groupId),
                CancellationToken.None);
        return Assert.IsType<Pegasus.Core.Intake.Unidentified.UnidentifiedItem>(item).Id;
    }

    /// <summary>
    /// A multi-file upload no registration was read from, registered as one
    /// Vehicle images record from its Unidentified item through the staff page.
    /// </summary>
    private static async Task<Guid> RegisterGroupAsync(
        WebApplicationFactory<Program> factory, HttpClient client, int imageCount, string registration)
    {
        var unidentifiedId = await UploadUnreadGroupAsync(factory, client, imageCount);
        var fields = new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = await IntakeWebDriver.GetAntiforgeryTokenAsync(client),
            ["operationKey"] = Guid.NewGuid().ToString("N"),
            ["editLeaseToken"] = (await RecordEditTestDriver.PressEditAsync(client, $"/Unidentified/{unidentifiedId:D}")).Token,
            ["vehicleRegistration"] = registration,
            ["reason"] = "Staff read the registration from the uploaded images."
        };
        using var registerResponse = await client.PostAsync(
            $"/Unidentified/{unidentifiedId:D}?handler=RegisterImages",
            new FormUrlEncodedContent(fields));
        Assert.Equal(HttpStatusCode.Redirect, registerResponse.StatusCode);

        await using var readScope = factory.Services.CreateAsyncScope();
        var record = Assert.Single(
            await readScope.ServiceProvider.GetRequiredService<IImageIntakeQueries>()
                .SearchByRegistrationAsync(registration.Replace(" ", string.Empty).ToUpperInvariant(), CancellationToken.None));
        return record.Id;
    }

    /// <summary>
    /// Split images on a record being edited: every picture but the one it was
    /// registered from has a tick that posts with the dialog, and the split
    /// pictures become a record both histories name.
    /// </summary>
    [Fact]
    public async Task StaffSplitTickedPicturesOffARecordTheyAreEditing()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var recordId = await RegisterGroupAsync(factory, client, 3, "AB12 CDE");
        await ImageIntakeTestData.ProcessImageCaseCustodyAsync(factory);
        Assert.DoesNotContain("data-gallery-tick",
            await IntakeWebDriver.GetHtmlAsync(client, $"/VehicleImages/{recordId:D}"), StringComparison.Ordinal);
        var edit = await ClaimEditAsync(factory, client, recordId);
        var ticks = Regex.Matches(edit.Html, "<input type=\"checkbox\" class=\"gallery-tick\"[^>]*value=\"(?<id>[^\"]+)\" form=\"split-images-form\" aria-label=\"Select shot-[23]\\.png\"");
        Assert.Equal(2, ticks.Count);
        Assert.Equal(2, Regex.Count(edit.Html, "<label class=\"gallery-tick-press\"><input type=\"checkbox\" class=\"gallery-tick\""));
        Assert.Contains("data-dialog-open=\"split-images-dialog\"", edit.Html, StringComparison.Ordinal);

        async Task<HttpResponseMessage> SplitAsync(params string[] assetIds) => await client.PostAsync(
            $"/VehicleImages/{recordId:D}?handler=SplitImages",
            new FormUrlEncodedContent([
                new("__RequestVerificationToken", await IntakeWebDriver.GetAntiforgeryTokenAsync(client)),
                new("expectedVersion", edit.ExpectedVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new("editLeaseToken", edit.EditLeaseToken),
                new("vehicleRegistration", "xy34 zzz"),
                new("reason", "Another car."),
                .. assetIds.Select(id => new KeyValuePair<string, string>("assetIds", id))
            ]));

        using (var refused = await SplitAsync())
        {
            Assert.Contains("Select the images to split.", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        using (var split = await SplitAsync(ticks[1].Groups["id"].Value))
        {
            Assert.Equal(HttpStatusCode.Redirect, split.StatusCode);
        }

        await using var scope = factory.Services.CreateAsyncScope();
        var made = Assert.Single(await scope.ServiceProvider.GetRequiredService<IImageIntakeQueries>()
            .SearchByRegistrationAsync("XY34ZZZ", CancellationToken.None));
        Assert.Contains("Images split to XY34ZZZ-01. Another car.",
            await IntakeWebDriver.GetHtmlAsync(client, $"/VehicleImages/{recordId:D}"), StringComparison.Ordinal);
        Assert.Contains("Images split from AB12CDE-01. Another car.",
            await IntakeWebDriver.GetHtmlAsync(client, $"/VehicleImages/{made.Id:D}"), StringComparison.Ordinal);
    }

    /// <summary>
    /// The Unidentified page being edited offers a tick on every picture of an
    /// open group item. The ticked one becomes a Vehicle images record and the item stays
    /// open with the rest; at least one picture must stay.
    /// </summary>
    [Fact]
    public async Task StaffSplitATickedPictureOffAnUnidentifiedItem()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var itemId = await UploadUnreadGroupAsync(factory, client, 2);
        var path = $"/Unidentified/{itemId:D}";
        Assert.DoesNotContain("data-gallery-tick",
            await IntakeWebDriver.GetHtmlAsync(client, path), StringComparison.Ordinal);
        var (editToken, before) = await RecordEditTestDriver.PressEditAsync(client, path);
        var ticks = Regex.Matches(before, "<input type=\"checkbox\" class=\"gallery-tick\"[^>]*value=\"(?<id>[^\"]+)\" form=\"split-images-form\"");
        Assert.Equal(2, ticks.Count);
        Assert.Contains("data-dialog-open=\"split-images-dialog\"", before, StringComparison.Ordinal);
        Assert.Contains("id=\"split-images-form\"", before, StringComparison.Ordinal);

        async Task SplitAsync(string operationKey, params string[] assetIds)
        {
            using var response = await client.PostAsync(
                $"{path}?handler=SplitImages",
                new FormUrlEncodedContent([
                    new("__RequestVerificationToken", await IntakeWebDriver.GetAntiforgeryTokenAsync(client)),
                    new("operationKey", operationKey),
                    new("editLeaseToken", editToken),
                    new("vehicleRegistration", "xy34 zzz"),
                    new("reason", "Another car."),
                    .. assetIds.Select(id => new KeyValuePair<string, string>("assetIds", id))
                ]));
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        }

        await SplitAsync("split-item-all", [.. ticks.Select(tick => tick.Groups["id"].Value)]);
        Assert.Contains("At least one image must stay on the record.",
            await IntakeWebDriver.GetHtmlAsync(client, path), StringComparison.Ordinal);
        await SplitAsync("split-item-one", ticks[1].Groups["id"].Value);

        var after = await IntakeWebDriver.GetHtmlAsync(client, path);
        Assert.Contains("Registered as vehicle images XY34ZZZ-01.", after, StringComparison.Ordinal);
        Assert.Contains("Images split to XY34ZZZ-01. Another car.", after, StringComparison.Ordinal);
        Assert.Contains("handler=RegisterImages", after, StringComparison.Ordinal);
        await using var scope = factory.Services.CreateAsyncScope();
        Assert.Single(await scope.ServiceProvider.GetRequiredService<IImageIntakeQueries>()
            .SearchByRegistrationAsync("XY34ZZZ", CancellationToken.None));
    }

    /// <summary>
    /// A multi-file upload no registration was read from is one Unidentified
    /// item for the whole group. Register images on that item takes the
    /// registration and registers the group as one vehicle-images record,
    /// moving every member and resolving the item; a replayed post adds nothing.
    /// </summary>
    [Fact]
    public async Task StaffRegistersAnUnreadUploadGroupFromItsUnidentifiedItem()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var upload = await IntakeWebDriver.PostUploadManyAsync(
            client,
            form.AntiforgeryToken,
            form.ExternalReceiptToken,
            [
                ("overview.png", "image/png", Convert.FromBase64String(MultiFormatFixture.TinyPngBase64)),
                ("close-up.png", "image/png", Convert.FromBase64String(MultiFormatFixture.TinyPngBase64))
            ]);
        Assert.Equal(HttpStatusCode.Redirect, upload.StatusCode);
        var groupId = Guid.Parse(upload.Location!.OriginalString.Split('/').Last());
        await IntakeWebDriver.ProcessQueuedAsync(factory, upload);

        Guid unidentifiedId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(scope.ServiceProvider);
            var item = await scope.ServiceProvider
                .GetRequiredService<Pegasus.Core.Intake.Unidentified.IUnidentifiedStore>()
                .GetByOriginAsync(
                    Pegasus.Core.Intake.Unidentified.UnidentifiedOrigin.SubmissionGroup(groupId),
                    CancellationToken.None);
            var open = Assert.IsType<Pegasus.Core.Intake.Unidentified.UnidentifiedItem>(item);
            Assert.Equal(Pegasus.Core.Intake.Unidentified.UnidentifiedState.Open, open.State);
            unidentifiedId = open.Id;
            var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
            await scope.ServiceProvider.GetRequiredService<IIntakeRecordTimelineStore>().AddAsync(
                new(IntakeRecord.Unidentified(open.Id), actor, "before-register", "Both photographs came from the garage."),
                IntakeWebApplicationFactory.FixedUtcNow, CancellationToken.None);
        }

        var (editToken, detailsBefore) = await RecordEditTestDriver.PressEditAsync(client, $"/Unidentified/{unidentifiedId:D}");
        Assert.Contains("handler=RegisterImages", detailsBefore, StringComparison.Ordinal);
        Assert.Contains(
            "data-dialog-open=\"unidentified-register-dialog\" data-unidentified-action=\"register\"",
            detailsBefore,
            StringComparison.Ordinal);

        var fields = new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = await IntakeWebDriver.GetAntiforgeryTokenAsync(client),
            ["operationKey"] = Guid.NewGuid().ToString("N"),
            ["editLeaseToken"] = editToken,
            ["vehicleRegistration"] = "ab12 cde",
            ["reason"] = "Staff read the registration from the uploaded images."
        };
        using (var registerResponse = await client.PostAsync(
                   $"/Unidentified/{unidentifiedId:D}?handler=RegisterImages",
                   new FormUrlEncodedContent(fields)))
        {
            Assert.Equal(HttpStatusCode.Redirect, registerResponse.StatusCode);
        }

        using (var replayResponse = await client.PostAsync(
                   $"/Unidentified/{unidentifiedId:D}?handler=RegisterImages",
                   new FormUrlEncodedContent(fields)))
        {
            Assert.Equal(HttpStatusCode.Redirect, replayResponse.StatusCode);
        }

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var group = await scope.ServiceProvider
                .GetRequiredService<IIntakeSubmissionGroupStore>()
                .GetAsync(groupId, CancellationToken.None);
            var receipts = scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>();
            var imageIntakes = scope.ServiceProvider.GetRequiredService<IImageIntakeQueries>();
            var recordIds = new HashSet<Guid>();
            foreach (var member in group!.Members)
            {
                var receipt = await receipts.GetAsync(member.ProcessedReceiptId!.Value, CancellationToken.None);
                Assert.Equal(IntakeDecision.ImageIntakeRegistered, receipt!.Decision);
                var detail = await imageIntakes.GetByOriginReceiptAsync(receipt.Id, CancellationToken.None);
                Assert.Equal("AB12CDE-01", detail!.Record.ImageIntakeReference);
                Assert.Equal(groupId, detail.Record.SubmissionGroupId);
                recordIds.Add(detail.Record.Id);
            }

            var recordId = Assert.Single(recordIds);
            var item = await scope.ServiceProvider
                .GetRequiredService<Pegasus.Core.Intake.Unidentified.IUnidentifiedStore>()
                .GetAsync(unidentifiedId, CancellationToken.None);
            Assert.Equal(Pegasus.Core.Intake.Unidentified.UnidentifiedState.Resolved, item!.State);
            Assert.Equal(
                Pegasus.Core.Intake.Unidentified.UnidentifiedResolutionTargetKind.ImageIntake,
                item.ResolutionTargetKind);
            Assert.Equal(recordId.ToString("N"), item.ResolutionTargetId);
            var sourceNotes = await scope.ServiceProvider.GetRequiredService<IIntakeRecordTimelineStore>()
                .ListNotesAsync(IntakeRecord.VehicleImages(recordId), 1, CancellationToken.None);
            var note = Assert.Single(sourceNotes.Items);
            Assert.Equal(unidentifiedId, note.UnidentifiedItemId);
            Assert.Equal(item.Reference, note.UnidentifiedReference);
            Assert.Equal("Both photographs came from the garage.", note.Reason);
        }

        var search = await IntakeWebDriver.GetHtmlAsync(client, "/Search?registration=AB12CDE&kind=images");
        Assert.Single(Regex.Matches(search, "AB12CDE-0\\d").Select(match => match.Value).Distinct());
    }

    /// <summary>
    /// A browser keeps an intake image for a week only when the address names
    /// the content it is answered with. An address without the hash, or with
    /// an old one, is never kept, so a changed image is never shown stale.
    /// </summary>
    [Fact]
    public async Task AnIntakeImageIsKeptByTheBrowserOnlyWhenItsAddressNamesItsContent()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var upload = await IntakeWebDriver.UploadAndProcessAsync(
            factory,
            client,
            "vehicle.png",
            "image/png",
            Convert.FromBase64String(MultiFormatFixture.TinyPngBase64),
            Guid.NewGuid().ToString("N"));
        var receiptId = IntakeWebDriver.ReceiptId(upload);
        IntakeReceipt receipt;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            receipt = Assert.IsType<IntakeReceipt>(await scope.ServiceProvider
                .GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(receiptId, CancellationToken.None));
        }
        var asset = Assert.IsType<IntakeAssetRecord>(IntakeFileIdentity.SourceAsset(receipt));
        var assetRoute = $"/Received/{receiptId:D}/Asset/{asset.Id:D}";
        var named = $"{assetRoute}?v={asset.ContentHash}";

        // The record's gallery links the address that names the content.
        var unidentifiedId = await OpenUnidentifiedIdAsync(factory, receiptId);
        var record = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{unidentifiedId:D}");
        Assert.Contains($"href=\"{named}\"", record, StringComparison.OrdinalIgnoreCase);
        // The tile itself is a rendering at tile size, even though nothing is
        // recorded on the image; only the link is the original.
        Assert.Contains(
            $"src=\"{assetRoute}?size=thumb&amp;v={asset.ContentHash}&amp;prep=0&amp;renderer={CaseDocumentThumbnails.RendererIdentity}\"",
            record,
            StringComparison.OrdinalIgnoreCase);

        using (var kept = await client.GetAsync(named))
        {
            Assert.Equal(HttpStatusCode.OK, kept.StatusCode);
            var caching = kept.Headers.CacheControl!;
            Assert.True(caching.Private);
            Assert.Equal(TimeSpan.FromDays(7), caching.MaxAge);
            Assert.Contains(caching.Extensions, directive => directive.Name == "immutable");
            Assert.Equal($"\"{asset.ContentHash.ToLowerInvariant()}\"", kept.Headers.ETag!.Tag);
            // The whole file, byte for byte.
            Assert.Equal(
                Convert.FromBase64String(MultiFormatFixture.TinyPngBase64),
                await kept.Content.ReadAsByteArrayAsync());
        }
        foreach (var uncached in new[] { assetRoute, $"{assetRoute}?v={new string('0', 64)}" })
        {
            using var response = await client.GetAsync(uncached);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl!.NoStore);
            Assert.Null(response.Headers.CacheControl.MaxAge);
            Assert.Null(response.Headers.ETag);
        }

        // The receipt's own image route follows the same rule.
        using (var image = await client.GetAsync($"/Received/{receiptId:D}/Image?v={receipt.SourceHash}"))
        {
            Assert.Equal(HttpStatusCode.OK, image.StatusCode);
            Assert.Equal(TimeSpan.FromDays(7), image.Headers.CacheControl!.MaxAge);
            Assert.Equal($"\"{receipt.SourceHash.ToLowerInvariant()}\"", image.Headers.ETag!.Tag);
        }
        using (var image = await client.GetAsync($"/Received/{receiptId:D}/Image"))
        {
            Assert.True(image.Headers.CacheControl!.NoStore);
            Assert.Null(image.Headers.ETag);
        }
    }

    /// <summary>
    /// One asset download reads that one asset. It does not load the receipt's
    /// whole aggregate, whose tail is the Case link and the allocation attempts.
    /// </summary>
    [Fact]
    public async Task AnAssetDownloadReadsTheOneAssetNotTheReceiptAggregate()
    {
        var reads = new SqlStatementCounter();
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine(),
            commandInterceptor: reads);
        using var client = IntakeWebDriver.CreateClient(factory);
        var upload = await IntakeWebDriver.UploadAndProcessAsync(
            factory,
            client,
            "vehicle.png",
            "image/png",
            Convert.FromBase64String(MultiFormatFixture.TinyPngBase64),
            Guid.NewGuid().ToString("N"));
        var receiptId = IntakeWebDriver.ReceiptId(upload);
        IntakeAssetRecord asset;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            asset = Assert.IsType<IntakeAssetRecord>(IntakeFileIdentity.SourceAsset(
                Assert.IsType<IntakeReceipt>(await scope.ServiceProvider
                    .GetRequiredService<IIntakeReceiptQueries>()
                    .GetAsync(receiptId, CancellationToken.None))));
        }

        reads.Reset();
        using var response = await client.GetAsync(
            $"/Received/{receiptId:D}/Asset/{asset.Id:D}?v={asset.ContentHash}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            Convert.FromBase64String(MultiFormatFixture.TinyPngBase64),
            await response.Content.ReadAsByteArrayAsync());
        var statements = reads.ReaderStatements;
        // The reads that authenticate the request (the account, its roles and
        // claims) depend on the account setup, not on the download, so they are
        // set aside. Nothing else in this pipeline reads the database, and the
        // queued provider work is idle, so what is left is the download's own.
        var download = statements
            .Where(sql => !sql.Contains("[AspNet", StringComparison.Ordinal))
            .ToArray();
        // Two reader commands, both on IntakeAssets: the one-asset read, then
        // the local custody reader's own read of that asset. Before this
        // change it was four: the receipt aggregate (one command with its six
        // includes; no split query is configured), the Case link lookup and
        // the allocation attempt lookup that follow it, then the custody
        // reader's read.
        Assert.Equal(2, download.Length);
        Assert.All(download, sql => Assert.Contains("[IntakeAssets]", sql, StringComparison.Ordinal));
        // Only the receipt aggregate reads these: its allocation attempt and
        // the three decisions it includes. Their absence means the aggregate
        // was not loaded.
        string[] aggregateOnly =
        [
            "[IntakeAllocationAttempts]",
            "[IntakeMailRouteDecisions]",
            "[IntakeMailClassificationDecisions]",
            "[IntakeCaseMatchDecisions]"
        ];
        Assert.DoesNotContain(
            statements,
            sql => aggregateOnly.Any(table => sql.Contains(table, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ConfidentMailboxReadFilesOnTheUnambiguousCaseWithoutRegistering()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine("AB12CDE"));
        using var client = IntakeWebDriver.CreateClient(factory);

        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "AB12 CDE", "AUTO-WEB-01");
        var receiptId = await AllocationTestData.SubmitAndProcessAsync(
            services,
            new IntakeSource(
                "vehicle.png",
                "image/png",
                Convert.FromBase64String(MultiFormatFixture.TinyPngBase64),
                services.GetRequiredService<TimeProvider>().GetUtcNow(),
                "system-worker:approved-inbox-poller",
                new(IntakeSourceChannel.Mailbox, $"image-auto:{Guid.NewGuid():N}")),
            $"mailbox-image-auto:{Guid.NewGuid():N}");
        var receipt = await services
            .GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(receiptId, CancellationToken.None);
        // The images join the matched Case: no Image intake and no record
        // folder are made for them (operator, 11 October 2026).
        Assert.Equal(caseId, receipt!.CurrentCaseId);
        Assert.NotEqual(IntakeDecision.ImageIntakeRegistered, receipt.Decision);
        Assert.Null(await services
            .GetRequiredService<IImageIntakeQueries>()
            .GetByOriginReceiptAsync(receiptId, CancellationToken.None));
        Assert.Equal(0, await AllocationTestData.CountAsync(factory.Services, "ImageIntakes"));
        await using (var context = await (await factory.DatabaseAsync).CreateContextAsync())
        {
            Assert.False(await context.ExternalWorkItems.AsNoTracking()
                .AnyAsync(item => item.Kind == ExternalWorkKinds.CreateImageCaseCustody));
        }

        var suggestions = await services
            .GetRequiredService<IVrmSuggestionStore>()
            .ListForReceiptAsync(receiptId, CancellationToken.None);
        var suggestion = Assert.Single(suggestions);
        Assert.Equal(ImageVrmSuggestionDisposition.Confirmed, suggestion.Disposition);
    }

    /// <summary>
    /// A Tractable capture e-mail:
    /// its PDF's printed registration, not a plate read, files the photographs
    /// on the matching Case; every photograph on the images page is kept
    /// whatever its size and the letterhead logo and page icons are not; and
    /// the PDF's vehicle identity fills only what the Case left empty.
    /// </summary>
    [Fact]
    public async Task ACaptureEmailFilesItsPhotographsOnThePrintedRegistrationsCaseAndFillsItsGaps()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine("ZZ99ZZZ"));
        using var client = IntakeWebDriver.CreateClient(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "AB12 CDE", "CAPTURE-WEB-01");
        var filledFields = new[]
        {
            CaseDataFieldNames.VehicleMake,
            CaseDataFieldNames.VehicleModel,
            CaseDataFieldNames.VehicleMileage,
            CaseDataFieldNames.IncidentDate
        };
        var seeded = await CurrentCaseDataAsync(factory, caseId, filledFields);

        var small = CaptureImage(800, 600, seed: 1, noisy: false);
        var large = CaptureImage(400, 533, seed: 2, noisy: true);
        var email = IntakeTestEvidence.CreateEmail(
            "tractable.eml",
            "New completed lead",
            senderAddress: "noreply@tractable.ai",
            subject: "New completed lead: Book Test in today",
            attachments: [("LINE_LEVEL_ESTIMATE.pdf", "application/pdf", CapturePdf(small, large))]);
        var receiptId = await AllocationTestData.SubmitAndProcessAsync(
            services,
            new IntakeSource(
                email.FileName,
                email.MediaType,
                email.Content,
                services.GetRequiredService<TimeProvider>().GetUtcNow(),
                "system-worker:approved-inbox-poller",
                new(IntakeSourceChannel.Mailbox, $"capture:{Guid.NewGuid():N}")),
            $"mailbox-capture:{Guid.NewGuid():N}");

        var receipt = await services.GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(receiptId, CancellationToken.None);
        Assert.Equal(caseId, receipt!.CurrentCaseId);
        Assert.Null(await services.GetRequiredService<IImageIntakeQueries>()
            .GetByOriginReceiptAsync(receiptId, CancellationToken.None));
        // The printed registration paired the photographs: no plate was read.
        Assert.Empty(await services.GetRequiredService<IVrmSuggestionStore>()
            .ListForReceiptAsync(receiptId, CancellationToken.None));

        var embedded = receipt.AssetRecords
            .Where(asset => asset.Kind == IntakeAssetKind.EmbeddedImage)
            .ToArray();
        Assert.All(embedded, asset => Assert.Equal("image/jpeg", asset.MediaType));
        Assert.Equal(3, embedded.Length);
        var photographs = InstructionEvidenceImages.Select(receipt.AssetRecords);
        Assert.Equal(2, photographs.Count);
        Assert.Contains(photographs, photograph => photograph.ContentLength == small.Length);

        var after = await CurrentCaseDataAsync(factory, caseId, filledFields);
        var printed = new Dictionary<string, string>
        {
            [CaseDataFieldNames.VehicleMake] = "Toyota",
            [CaseDataFieldNames.VehicleModel] = "Prius",
            [CaseDataFieldNames.VehicleMileage] = "251525",
            [CaseDataFieldNames.IncidentDate] = "2026-07-17"
        };
        foreach (var field in filledFields)
        {
            Assert.Equal(seeded[field] ?? printed[field], after[field]);
        }

        await using var context = await (await factory.DatabaseAsync).CreateContextAsync();
        var vin = await context.CaseAssessmentFields.AsNoTracking()
            .SingleAsync(item => item.WorkId == caseId && item.FieldPath == AssessmentVocabulary.VehicleVin);
        Assert.Equal("JTDKB3FU703577122", vin.Value);
        Assert.Equal(VehicleCaptureFill.RecorderId, vin.RecordedBy);
    }

    [Theory]
    [InlineData("AB12 CDE")]
    [InlineData(null)]
    public async Task CaptureMileageAlwaysRecordsTheWorkChange(string? printedRegistration)
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(factory, client, "AB12 CDE", "CAPTURE-MILEAGE");
        long version;
        await using (var context = await (await factory.DatabaseAsync).CreateContextAsync())
        {
            var rows = await context.CaseDataFields.Where(item => item.WorkId == caseId
                && (item.FieldName == CaseDataFieldNames.VehicleMileage || item.FieldName == CaseDataFieldNames.VehicleMileageUnit)).ToListAsync();
            context.CaseDataFields.RemoveRange(rows);
            var old = await context.WorkMileageCandidates.Where(item => item.WorkId == caseId).ToListAsync();
            var ids = old.Select(item => item.Id).ToArray();
            context.WorkMileageDecisions.RemoveRange(await context.WorkMileageDecisions.Where(item => ids.Contains(item.CandidateId)).ToListAsync());
            context.WorkMileageCandidates.RemoveRange(old);
            version = await context.CaseWorkflows.Where(item => item.CaseId == caseId).Select(item => item.Version).SingleAsync();
            await context.SaveChangesAsync();
        }
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IFillCaseFromVehicleCapture>().FillAsync(caseId,
            new VehicleCaptureReading(Guid.NewGuid(), Guid.NewGuid(), "capture", printedRegistration!, null, null, null, 45000, null), default);
        await using var after = await (await factory.DatabaseAsync).CreateContextAsync();
        Assert.True(await after.CaseWorkflows.Where(item => item.CaseId == caseId).Select(item => item.Version).SingleAsync() > version);
        var history = await after.CaseWorkflowEvents.SingleAsync(item => item.CaseId == caseId && item.EventType == EfVehicleCaptureFill.EventType);
        Assert.Contains("\"mileageChange\":\"Filled\"", history.ResultJson, StringComparison.Ordinal);
        var fields = await after.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
        Assert.Equal("45000", CaseDataFieldValues.Accepted(fields, CaseDataFieldNames.VehicleMileage));
    }

    /// <summary>
    /// A capture e-mail whose printed registration no Case holds registers
    /// nothing: no Image intake, no Case and no Unidentified item. It stays
    /// image-only and NeedsSorting, waiting in No Case Found with its
    /// photographs.
    /// </summary>
    [Fact]
    public async Task ACaptureEmailNoCaseHoldsRegistersNothingAndIsNotUnidentified()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine("ZZ99ZZZ"));
        using var client = IntakeWebDriver.CreateClient(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var email = IntakeTestEvidence.CreateEmail(
            "tractable-no-case.eml",
            "New completed lead",
            senderAddress: "noreply@tractable.ai",
            subject: "New completed lead: Book Test in today",
            attachments:
            [
                ("LINE_LEVEL_ESTIMATE.pdf", "application/pdf", CapturePdf(
                    CaptureImage(800, 600, seed: 1, noisy: false),
                    CaptureImage(400, 533, seed: 2, noisy: true)))
            ]);
        var receiptId = await AllocationTestData.SubmitAndProcessAsync(
            services,
            new IntakeSource(
                email.FileName,
                email.MediaType,
                email.Content,
                services.GetRequiredService<TimeProvider>().GetUtcNow(),
                "system-worker:approved-inbox-poller",
                new(IntakeSourceChannel.Mailbox, $"capture-no-case:{Guid.NewGuid():N}")),
            $"mailbox-capture-no-case:{Guid.NewGuid():N}");

        var receipt = await services.GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(receiptId, CancellationToken.None);
        Assert.Null(receipt!.CurrentCaseId);
        Assert.Equal(IntakeDecision.NeedsSorting, receipt.Decision);
        Assert.True(ImageIntakeLifecycleRules.IsImageOnlyMaterial(receipt));
        Assert.Null(await services.GetRequiredService<IImageIntakeQueries>()
            .GetByOriginReceiptAsync(receiptId, CancellationToken.None));
        await using var context = await (await factory.DatabaseAsync).CreateContextAsync();
        Assert.False(await context.UnidentifiedItems.AsNoTracking()
            .AnyAsync(item => item.OriginId == receiptId));
    }

    private static async Task<Dictionary<string, string?>> CurrentCaseDataAsync(
        IntakeWebApplicationFactory factory,
        Guid caseId,
        string[] fieldNames)
    {
        await using var context = await (await factory.DatabaseAsync).CreateContextAsync();
        var rows = await context.CaseDataFields.AsNoTracking()
            .Where(item => item.WorkId == caseId
                && fieldNames.Contains(item.FieldName)
                && (item.ValueKind == "fact" || item.ValueKind == "confirmed"))
            .ToListAsync();
        return fieldNames.ToDictionary(
            name => name,
            name => rows
                .Where(row => row.FieldName == name)
                .OrderBy(row => row.ValueKind == "confirmed" ? 0 : 1)
                .Select(row => row.Value)
                .FirstOrDefault());
    }

    /// <summary>
    /// The capture PDF's layout as the samples print it: a letterhead logo and
    /// a page icon beside the vehicle block, an estimate page, and the
    /// photograph page with its icon, a small photograph and one photograph
    /// printed twice.
    /// </summary>
    internal static byte[] CapturePdf(byte[] small, byte[] large)
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        void Lines(PdfPageBuilder page, params string[] lines)
        {
            for (var index = 0; index < lines.Length; index++)
            {
                page.AddText(lines[index], 9, new PdfPoint(36, 760 - index * 14), font);
            }
        }

        var first = builder.AddPage(PageSize.A4);
        first.AddPng(CaptureImage(1016, 565, seed: 3, noisy: true, SKEncodedImageFormat.Png), new PdfRectangle(36, 790, 101, 826));
        first.AddPng(CaptureImage(70, 65, seed: 4, noisy: true, SKEncodedImageFormat.Png), new PdfRectangle(500, 20, 520, 38));
        Lines(
            first,
            "collisionengineers",
            "Accident Date: Fri Jul 17 2026 Submission date: Fri Jul 17 2026 Case ID: 9992bf95-964d-4d6f-93c7-fa6cdf1bea67",
            "Case Details",
            "Vehicle Information",
            "Producer Toyota",
            "Model Prius",
            "Type -",
            "Year of Production 2017",
            "VIN JTDKB3FU703577122",
            "Registration Number Ab12cde",
            "Registration Date -",
            "Mileage 251,525");

        var estimate = builder.AddPage(PageSize.A4);
        Lines(estimate, "Preliminary AI Estimate", "Total excluding tax 2,620.91");

        var images = builder.AddPage(PageSize.A4);
        Lines(images, "Submitted Vehicle Images");
        images.AddPng(CaptureImage(70, 65, seed: 4, noisy: true, SKEncodedImageFormat.Png), new PdfRectangle(500, 20, 520, 38));
        images.AddJpeg(small, new PdfRectangle(36, 420, 276, 600));
        images.AddJpeg(large, new PdfRectangle(300, 420, 540, 740));
        images.AddJpeg(large, new PdfRectangle(36, 60, 276, 380));
        return builder.Build();
    }

    internal static byte[] CaptureImage(
        int width,
        int height,
        int seed,
        bool noisy,
        SKEncodedImageFormat format = SKEncodedImageFormat.Jpeg)
    {
        using var bitmap = new SKBitmap(width, height);
        var random = new Random(seed);
        var flat = new SKColor((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256));
        bitmap.Pixels = Enumerable.Range(0, width * height)
            .Select(_ => noisy
                ? new SKColor((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256))
                : flat)
            .ToArray();
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(format, 90);
        return encoded.ToArray();
    }

    /// <summary>
    /// The whole staff decision over HTTP: an Image Intake shows `Not known`
    /// until someone records a principal, offers only the active principals,
    /// and lets them be set, replaced and cleared again.
    /// </summary>
    [Fact]
    public async Task StaffSetsReplacesAndClearsTheImageIntakePrincipal()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var alpha = await ImageIntakeTestData.SeedPrincipalAsync(factory.Services, "ALPHA");
        var beta = await ImageIntakeTestData.SeedPrincipalAsync(factory.Services, "BETA");
        var retired = await ImageIntakeTestData.SeedPrincipalAsync(
            factory.Services,
            "GAMMA",
            isActive: false);
        var imageIntakeId = await RegisterImageIntakeForPrincipalAsync(factory, client);

        var initial = await IntakeWebDriver.GetHtmlAsync(client, $"/VehicleImages/{imageIntakeId:D}");
        foreach (var tab in new[] { "files", "correspondence", "notes", "history" })
        {
            Assert.Contains($"data-file-tab=\"{tab}\"", initial, StringComparison.Ordinal);
            Assert.Contains($"data-file-tab-panel=\"{tab}\"", initial, StringComparison.Ordinal);
        }
        Assert.Contains("data-record-note-form", initial, StringComparison.Ordinal);
        Assert.Contains("maxlength=\"2000\"", initial, StringComparison.Ordinal);
        using var posted = await client.PostAsync(
            $"/VehicleImages/{imageIntakeId:D}?handler=AddNote",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = await IntakeWebDriver.GetAntiforgeryTokenAsync(client),
                ["operationKey"] = Guid.NewGuid().ToString("N"),
                ["note"] = "Please confirm the Principal."
            }));
        Assert.Equal(HttpStatusCode.Redirect, posted.StatusCode);
        Assert.Equal($"/VehicleImages/{imageIntakeId:D}#record-notes", posted.Headers.Location?.OriginalString);
        AssertPrincipalFact(initial, "Not known");
        Assert.Contains("Edit record", initial, StringComparison.Ordinal);
        Assert.DoesNotContain($"value=\"{alpha:D}\"", initial, StringComparison.Ordinal);

        var edit = await ClaimEditAsync(factory, client, imageIntakeId);
        Assert.Contains("Please confirm the Principal.", edit.Html, StringComparison.Ordinal);
        Assert.Contains($"value=\"{alpha:D}\"", edit.Html, StringComparison.Ordinal);
        Assert.Contains($"value=\"{beta:D}\"", edit.Html, StringComparison.Ordinal);
        Assert.DoesNotContain($"value=\"{retired:D}\"", edit.Html, StringComparison.Ordinal);
        // The empty option is a real selectable state, not a disabled prompt.
        Assert.Contains("<option value=\"\"", edit.Html, StringComparison.Ordinal);
        // The close dialogue renders without a warning consequence line.
        var closeDialogStart = edit.Html.IndexOf("id=\"image-intake-close-dialog\"", StringComparison.Ordinal);
        Assert.True(closeDialogStart >= 0, "Expected the close dialogue in Edit mode.");
        var closeDialogEnd = edit.Html.IndexOf("id=\"image-intake-close-dialog_reason\"", closeDialogStart, StringComparison.Ordinal);
        Assert.True(closeDialogEnd > closeDialogStart, "Expected the close dialogue reason field.");
        Assert.DoesNotContain("notice--warning", edit.Html[closeDialogStart..closeDialogEnd], StringComparison.Ordinal);
        Assert.DoesNotContain("Use only when formal instructions will not arrive", edit.Html, StringComparison.Ordinal);

        await PostPrincipalAsync(factory, client, imageIntakeId, alpha, edit);
        AssertPrincipalFact(
            await IntakeWebDriver.GetHtmlAsync(client, $"/VehicleImages/{imageIntakeId:D}"),
            "ALPHA");

        await PostPrincipalAsync(factory, client, imageIntakeId, beta);
        AssertPrincipalFact(
            await IntakeWebDriver.GetHtmlAsync(client, $"/VehicleImages/{imageIntakeId:D}"),
            "BETA");

        await PostPrincipalAsync(factory, client, imageIntakeId, null);
        AssertPrincipalFact(
            await IntakeWebDriver.GetHtmlAsync(client, $"/VehicleImages/{imageIntakeId:D}"),
            "Not known");
    }

    /// <summary>
    /// The pairing records the chat's Principal while a member of staff edits the record: the
    /// edit stands, and the page opened again saves in it at the version the pairing left.
    /// </summary>
    [Fact]
    public async Task AnEditCarriesOnPastThePrincipalTheSystemRecords()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var alpha = await ImageIntakeTestData.SeedPrincipalAsync(factory.Services, "ALPHA");
        var beta = await ImageIntakeTestData.SeedPrincipalAsync(factory.Services, "BETA");
        var imageIntakeId = await RegisterImageIntakeForPrincipalAsync(factory, client);
        var edit = await ClaimEditAsync(factory, client, imageIntakeId);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IImageIntakeStore>().SetPrincipalAsync(
                new(imageIntakeId, alpha, ActionActor.SystemWorker("image-pairing"), edit.ExpectedVersion),
                CancellationToken.None);
        }

        var reloaded = await IntakeWebDriver.GetHtmlAsync(client, $"/VehicleImages/{imageIntakeId:D}");
        Assert.Equal(edit.EditLeaseToken, RecordEditTestDriver.EditToken(reloaded));
        await PostPrincipalAsync(
            factory, client, imageIntakeId, beta, (edit.ExpectedVersion + 1, edit.EditLeaseToken, reloaded));
        AssertPrincipalFact(
            await IntakeWebDriver.GetHtmlAsync(client, $"/VehicleImages/{imageIntakeId:D}"),
            "BETA");
    }

    /// <summary>
    /// Every picture of a Vehicle images record holds it, not only the one it was registered from:
    /// a link of any of them from elsewhere is refused while a colleague edits the record.
    /// </summary>
    [Fact]
    public async Task EveryPictureOfARecordBeingEditedIsRefusedALinkFromElsewhere()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var recordId = await RegisterGroupAsync(factory, client, 2, "AB12 CDE");
        await ClaimScopeAsync(factory, recordId, ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]));

        await using var context = await (await factory.DatabaseAsync).CreateContextAsync();
        var receiptIds = await context.IntakeReceipts.Select(receipt => receipt.Id).ToListAsync();
        Assert.Equal(2, receiptIds.Count);
        await using var scope = factory.Services.CreateAsyncScope();
        var scopes = scope.ServiceProvider.GetRequiredService<IEditScopeLeases>();
        var linker = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
        foreach (var receiptId in receiptIds)
        {
            var refused = await Assert.ThrowsAsync<EditScopeConflictException>(() =>
                scopes.RequireMaterialFreeAsync([receiptId], linker, CancellationToken.None));
            Assert.Equal((EditScopeKind.ImageIntake, recordId), (refused.ScopeKind, refused.RecordId));
        }
    }

    /// <summary>
    /// Staff correct the as-read registration in edit mode: the ribbon shows
    /// the new registration under the same Image reference and the history
    /// names the correction; an unusable value is refused on the page.
    /// </summary>
    [Fact]
    public async Task StaffCorrectTheRegistrationOfARegisteredRecord()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var imageIntakeId = await RegisterImageIntakeForPrincipalAsync(factory, client);
        var before = await IntakeWebDriver.GetHtmlAsync(client, $"/VehicleImages/{imageIntakeId:D}");
        Assert.DoesNotContain("data-image-registration-form", before, StringComparison.Ordinal);

        var edit = await ClaimEditAsync(factory, client, imageIntakeId);
        Assert.Contains("data-image-registration-form", edit.Html, StringComparison.Ordinal);
        Assert.Contains("value=\"AB12CDE\"", edit.Html, StringComparison.Ordinal);

        var token = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var refused = await client.PostAsync(
            $"/VehicleImages/{imageIntakeId:D}?handler=CorrectRegistration",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
                ["registration"] = " - ",
                ["expectedVersion"] = edit.ExpectedVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["editLeaseToken"] = edit.EditLeaseToken
            }));
        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);

        using var response = await client.PostAsync(
            $"/VehicleImages/{imageIntakeId:D}?handler=CorrectRegistration",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
                ["registration"] = "ab12 cdx",
                ["expectedVersion"] = edit.ExpectedVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["editLeaseToken"] = edit.EditLeaseToken
            }));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);

        var after = await IntakeWebDriver.GetHtmlAsync(client, $"/VehicleImages/{imageIntakeId:D}");
        Assert.Contains("AB12CDX", after, StringComparison.Ordinal);
        Assert.Contains("AB12CDE-01", after, StringComparison.Ordinal);
        Assert.Contains("Registration corrected from AB12CDE to AB12CDX.", after, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(after, "Registration corrected"));
    }

    /// <summary>
    /// Issue 832: the candidate table names each candidate's Principal without
    /// filtering the staff list, and the page says why automation is withheld
    /// when the recorded Principal has no candidate of its own.
    /// </summary>
    [Fact]
    public async Task TheCandidateTableShowsEachPrincipalAndExplainsWithheldAutomation()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var alpha = await ImageIntakeTestData.SeedPrincipalAsync(factory.Services, "ALPHA");
        // The Case exists before the manual upload registers, so pairing leaves
        // it a staff choice: the record stays Awaiting instruction and lists it.
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "AB12 CDE", "WEB-PRINCIPAL-01");
        var imageIntakeId = await RegisterImageIntakeForPrincipalAsync(factory, client);
        Guid casePrincipal;
        await using (var context = await (await factory.DatabaseAsync).CreateContextAsync())
        {
            casePrincipal = await context.Cases.AsNoTracking()
                .Where(item => item.Id == caseId).Select(item => item.PrincipalId).SingleAsync();
        }

        var unknown = await IntakeWebDriver.GetHtmlAsync(client, $"/VehicleImages/{imageIntakeId:D}");
        AssertCandidatePrincipal(unknown, QdosPrincipal.Code);
        Assert.DoesNotContain("data-image-automation-withheld", unknown, StringComparison.Ordinal);

        await PostPrincipalAsync(factory, client, imageIntakeId, alpha);
        var disagreeing = await IntakeWebDriver.GetHtmlAsync(client, $"/VehicleImages/{imageIntakeId:D}");
        // Annotate, do not filter: the other Principal's Case stays listed.
        AssertCandidatePrincipal(disagreeing, QdosPrincipal.Code);
        Assert.Contains("data-image-automation-withheld=\"PrincipalDisagrees\"", disagreeing, StringComparison.Ordinal);
        Assert.Contains("belongs to the recorded Principal", disagreeing, StringComparison.Ordinal);

        await PostPrincipalAsync(factory, client, imageIntakeId, casePrincipal);
        var agreeing = await IntakeWebDriver.GetHtmlAsync(client, $"/VehicleImages/{imageIntakeId:D}");
        AssertCandidatePrincipal(agreeing, QdosPrincipal.Code);
        Assert.DoesNotContain("data-image-automation-withheld", agreeing, StringComparison.Ordinal);
    }

    /// <summary>
    /// A record made from several uploaded photographs shows each photograph's
    /// receipt beside its origin. The page reads those receipts together (one
    /// whole-receipt read for three receipts, where it once read one each).
    /// </summary>
    [Fact]
    public async Task TheRecordPageReadsAGroupsReceiptsInOneStatement()
    {
        var counter = new SqlStatementCounter();
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine("AB12CDE"),
            commandInterceptor: counter);
        using var client = IntakeWebDriver.CreateClient(factory);
        var png = Convert.FromBase64String(MultiFormatFixture.TinyPngBase64);
        var form = await IntakeWebDriver.GetUploadFormTokensAsync(client);
        var upload = await IntakeWebDriver.PostUploadManyAsync(
            client,
            form.AntiforgeryToken,
            form.ExternalReceiptToken,
            [
                ("overview.png", "image/png", png),
                ("close-up.png", "image/png", png),
                ("rear.png", "image/png", png)
            ]);
        Assert.Equal(HttpStatusCode.Redirect, upload.StatusCode);
        var processed = await IntakeWebDriver.ProcessQueuedAsync(factory, upload);
        Guid recordId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(scope.ServiceProvider);
            var detail = Assert.IsType<ImageIntakeDetail>(await scope.ServiceProvider
                .GetRequiredService<IImageIntakeQueries>()
                .GetByOriginReceiptAsync(IntakeWebDriver.ReceiptId(processed), CancellationToken.None));
            recordId = detail.Record.Id;
            var images = await scope.ServiceProvider
                .GetRequiredService<IImageIntakeQueries>()
                .ListImagesAsync(recordId, CancellationToken.None);
            Assert.Equal(3, images.Select(image => image.ReceiptId).Distinct().Count());
        }

        counter.Reset();
        var page = await IntakeWebDriver.GetHtmlAsync(client, $"/VehicleImages/{recordId:D}");

        Assert.Contains("overview.png", page, StringComparison.Ordinal);
        // A whole-receipt read is a receipt statement and an Assets statement:
        // count the receipt statements.
        Assert.Equal(
            1,
            counter.CountContaining(
                "[IntakeReceipts]",
                "[InstructionDrafts]",
                "[IntakeMailRouteDecisions]",
                "[IntakeManualAssociations]")
            - counter.CountContaining(
                "[IntakeReceipts]",
                "[IntakeAssets]",
                "[InstructionDrafts]",
                "[IntakeMailRouteDecisions]",
                "[IntakeManualAssociations]"));
    }

    private static void AssertCandidatePrincipal(string html, string expected)
    {
        var match = Regex.Match(html, "data-image-candidate-principal>(?<value>[^<]*)</td>");
        Assert.True(match.Success, "The candidate's Principal was not rendered.");
        Assert.Equal(expected, match.Groups["value"].Value.Trim());
    }

    internal static async Task<Guid> RegisterImageIntakeForPrincipalAsync(
        IntakeWebApplicationFactory factory,
        HttpClient client)
    {
        var upload = await IntakeWebDriver.UploadAndProcessAsync(
            factory,
            client,
            "principal-vehicle.png",
            "image/png",
            Convert.FromBase64String(MultiFormatFixture.TinyPngBase64),
            Guid.NewGuid().ToString("N"));
        var receiptId = IntakeWebDriver.ReceiptId(upload);
        var unidentifiedId = await OpenUnidentifiedIdAsync(factory, receiptId);
        var itemEdit = await RecordEditTestDriver.PressEditAsync(client, $"/Unidentified/{unidentifiedId:D}");
        var token = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var registerResponse = await client.PostAsync(
            $"/Unidentified/{unidentifiedId:D}?handler=RegisterImages",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
                ["operationKey"] = Guid.NewGuid().ToString("N"),
                ["editLeaseToken"] = itemEdit.Token,
                ["vehicleRegistration"] = "ab12 cde",
                ["reason"] = "Staff read the registration from the retained image."
            }));
        Assert.Equal(HttpStatusCode.Redirect, registerResponse.StatusCode);

        await using var scope = factory.Services.CreateAsyncScope();
        var detail = await scope.ServiceProvider
            .GetRequiredService<IImageIntakeQueries>()
            .GetByOriginReceiptAsync(receiptId, CancellationToken.None);
        return Assert.IsType<ImageIntakeDetail>(detail).Record.Id;
    }

    /// <summary>
    /// The open Unidentified item an image-only receipt with no readable
    /// registration raised: where Register images now lives (received file D2).
    /// </summary>
    private static WhatsAppMessageInput Message(string id, string chatJid, DateTimeOffset at, string sender) =>
        new(
            id, null, chatJid, false, null, sender, null, at, "chat", null, null, false, "photos of the car", null, null,
            null, null, null, false, null, null, null, null, null, null, null, null, null);

    private static async Task<Guid> OpenUnidentifiedIdAsync(IntakeWebApplicationFactory factory, Guid receiptId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var item = await scope.ServiceProvider
            .GetRequiredService<Pegasus.Core.Intake.Unidentified.IUnidentifiedStore>()
            .GetByOriginAsync(Pegasus.Core.Intake.Unidentified.UnidentifiedOrigin.Receipt(receiptId), CancellationToken.None);
        var open = Assert.IsType<Pegasus.Core.Intake.Unidentified.UnidentifiedItem>(item);
        Assert.Equal(Pegasus.Core.Intake.Unidentified.UnidentifiedState.Open, open.State);
        return open.Id;
    }

    private static async Task PostPrincipalAsync(
        IntakeWebApplicationFactory factory,
        HttpClient client,
        Guid imageIntakeId,
        Guid? principalId,
        (long ExpectedVersion, string EditLeaseToken, string Html)? edit = null)
    {
        var currentEdit = edit ?? await ClaimEditAsync(factory, client, imageIntakeId);
        var token = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var response = await client.PostAsync(
            $"/VehicleImages/{imageIntakeId:D}?handler=Principal",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
                ["principalId"] = principalId is { } id ? id.ToString("D") : string.Empty,
                ["expectedVersion"] = currentEdit.ExpectedVersion.ToString(
                    System.Globalization.CultureInfo.InvariantCulture),
                ["editLeaseToken"] = currentEdit.EditLeaseToken
            }));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    }

    private static async Task<(long ExpectedVersion, string EditLeaseToken, string Html)> ClaimEditAsync(
        IntakeWebApplicationFactory factory,
        HttpClient client,
        Guid imageIntakeId,
        bool takeOver = false)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var detail = Assert.IsType<ImageIntakeDetail>(await scope.ServiceProvider
            .GetRequiredService<IImageIntakeQueries>()
            .GetAsync(imageIntakeId, CancellationToken.None));
        var antiforgeryToken = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var response = await client.PostAsync(
            $"/VehicleImages/{imageIntakeId:D}?handler=Edit",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = antiforgeryToken,
                ["expectedVersion"] = detail.LifecycleVersion.ToString(
                    System.Globalization.CultureInfo.InvariantCulture),
                ["takeOver"] = takeOver ? "true" : "false"
            }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        var token = Regex.Match(
            html,
            "<input\\b(?=[^>]*\\bname=\"editLeaseToken\")[^>]*\\bvalue=\"(?<value>[^\"]*)\"[^>]*>",
            RegexOptions.CultureInvariant);
        Assert.True(token.Success, "The edit form must render its edit lease token.");
        return (
            detail.LifecycleVersion,
            WebUtility.HtmlDecode(token.Groups["value"].Value),
            html);
    }

    /// <summary>
    /// A colleague holds the Vehicle images record: the second editor's bar offers Ask to edit and
    /// nothing that takes the scope; once asked it reads the waiting line; after the answer window
    /// it offers Take over anyway, which opens the record for editing.
    /// </summary>
    [Fact]
    public async Task TheSecondEditorAsksThenTakesOverAnywayWhenUnanswered()
    {
        var clock = new CaseWorkflowPersistenceTests.MutableTimeProvider(IntakeWebApplicationFactory.FixedUtcNow);
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            timeProvider: clock,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var imageIntakeId = await RegisterImageIntakeForPrincipalAsync(factory, client);
        await ClaimScopeAsync(factory, imageIntakeId, ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]));

        var held = await IntakeWebDriver.GetHtmlAsync(client, $"/VehicleImages/{imageIntakeId:D}");
        Assert.Contains("data-record-ask-to-edit", held, StringComparison.Ordinal);
        Assert.Contains(">Ask to edit<", held, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"takeOver\"", held, StringComparison.Ordinal);
        Assert.DoesNotContain("data-record-edit-watch", held, StringComparison.Ordinal);

        using var asked = await PostFetchAsync(client, imageIntakeId, "RequestEdit", new Dictionary<string, string>
        {
            ["expectedVersion"] = (await LifecycleVersionAsync(factory, imageIntakeId)).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["operationKey"] = Guid.NewGuid().ToString("N")
        });
        Assert.Equal(HttpStatusCode.OK, asked.StatusCode);
        Assert.Contains("\"state\":\"pending\"", await asked.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var waiting = await IntakeWebDriver.GetHtmlAsync(client, $"/VehicleImages/{imageIntakeId:D}");
        Assert.Contains("data-edit-request-waiting", waiting, StringComparison.Ordinal);
        Assert.Contains("Waiting for", waiting, StringComparison.Ordinal);
        Assert.Contains("data-record-edit-watch", waiting, StringComparison.Ordinal);
        Assert.Contains("data-record-edit-withdraw", waiting, StringComparison.Ordinal);
        Assert.DoesNotContain("data-record-ask-to-edit", waiting, StringComparison.Ordinal);

        using var watched = await PostFetchAsync(client, imageIntakeId, "WatchEditRequest", new Dictionary<string, string>());
        Assert.Equal(HttpStatusCode.OK, watched.StatusCode);
        var watch = await watched.Content.ReadAsStringAsync();
        Assert.Contains("\"state\":\"pending\"", watch, StringComparison.Ordinal);
        Assert.Contains("\"isViewer\":true", watch, StringComparison.Ordinal);

        clock.Advance(CaseEditAuthority.RequestAnswerWindow + TimeSpan.FromSeconds(1));
        var unanswered = await IntakeWebDriver.GetHtmlAsync(client, $"/VehicleImages/{imageIntakeId:D}");
        Assert.Contains("Take over anyway", unanswered, StringComparison.Ordinal);
        Assert.Contains("name=\"takeOver\" value=\"true\"", unanswered, StringComparison.Ordinal);
        Assert.DoesNotContain("data-edit-request-waiting", unanswered, StringComparison.Ordinal);

        var edit = await ClaimEditAsync(factory, client, imageIntakeId, takeOver: true);
        Assert.Contains("data-edit-heartbeat", edit.Html, StringComparison.Ordinal);
    }

    /// <summary>
    /// While a colleague's request to the holder is being answered, a third editor is offered
    /// nothing: no Edit record, no Ask to edit, no Take over.
    /// </summary>
    [Fact]
    public async Task AThirdEditorIsOfferedNothingWhileAnotherEditorsRequestIsBeingAnswered()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var imageIntakeId = await RegisterImageIntakeForPrincipalAsync(factory, client);
        var holder = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
        await ClaimScopeAsync(factory, imageIntakeId, holder);
        await RaiseRequestAsync(
            factory, imageIntakeId, await LifecycleVersionAsync(factory, imageIntakeId),
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]), "third-editor-request");

        var html = await IntakeWebDriver.GetHtmlAsync(client, $"/VehicleImages/{imageIntakeId:D}");
        Assert.DoesNotContain("data-record-ask-to-edit", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Edit record", html, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"takeOver\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Take over", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// The edit-request popup's own opening tag: the shell's dialogs carry the open-on-load
    /// attribute on every page, so the flag is read on this dialog alone.
    /// </summary>
    private static string EditRequestDialogTag(string html)
    {
        var start = html.IndexOf("data-dialog=\"record-edit-request-dialog\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "The edit-request popup is not drawn.");
        var end = html.IndexOf('>', start);
        Assert.True(end > start, "The edit-request popup's tag does not close.");
        return html[start..end];
    }

    /// <summary>
    /// The holder's page opens the Accept or Deny popup for a request waiting on it, naming who
    /// asked and the record; Deny leaves them editing; Accept hands the scope to the one asking,
    /// and the page then reads their editing.
    /// </summary>
    [Fact]
    public async Task TheHolderAnswersARequestInAPopup()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var imageIntakeId = await RegisterImageIntakeForPrincipalAsync(factory, client);
        var edit = await ClaimEditAsync(factory, client, imageIntakeId);
        Assert.Contains("data-dialog=\"record-edit-request-dialog\"", edit.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-dialog-open-on-load", EditRequestDialogTag(edit.Html), StringComparison.Ordinal);

        var asker = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
        var request = await RaiseRequestAsync(factory, imageIntakeId, edit.ExpectedVersion, asker, "popup-request-one");
        var opened = await ResumeEditAsync(client, imageIntakeId, edit.ExpectedVersion);
        Assert.Contains("data-dialog-open-on-load=\"true\"", EditRequestDialogTag(opened), StringComparison.Ordinal);
        Assert.Contains("has asked to edit this Vehicle images record.", opened, StringComparison.Ordinal);
        Assert.Contains($"value=\"{request.Id:D}\"", opened, StringComparison.Ordinal);

        using var declined = await PostFetchAsync(client, imageIntakeId, "AnswerEditRequest", new Dictionary<string, string>
        {
            ["requestId"] = request.Id.ToString("D"),
            ["answer"] = "decline",
            ["editLeaseToken"] = edit.EditLeaseToken
        });
        Assert.Equal(HttpStatusCode.NoContent, declined.StatusCode);
        var still = await ResumeEditAsync(client, imageIntakeId, edit.ExpectedVersion);
        Assert.DoesNotContain("data-dialog-open-on-load", EditRequestDialogTag(still), StringComparison.Ordinal);

        var second = await RaiseRequestAsync(factory, imageIntakeId, edit.ExpectedVersion, asker, "popup-request-two");
        using var accepted = await PostFetchAsync(client, imageIntakeId, "AnswerEditRequest", new Dictionary<string, string>
        {
            ["requestId"] = second.Id.ToString("D"),
            ["answer"] = "accept",
            ["editLeaseToken"] = edit.EditLeaseToken
        });
        Assert.Equal(HttpStatusCode.NoContent, accepted.StatusCode);
        var after = await IntakeWebDriver.GetHtmlAsync(client, $"/VehicleImages/{imageIntakeId:D}");
        Assert.Contains("data-record-ask-to-edit", after, StringComparison.Ordinal);
        Assert.DoesNotContain("data-edit-heartbeat", after, StringComparison.Ordinal);
    }

    private static async Task ClaimScopeAsync(
        IntakeWebApplicationFactory factory,
        Guid imageIntakeId,
        ActionActor actor)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IEditScopeLeases>().ClaimAsync(
            new(EditScopeKind.ImageIntake, imageIntakeId, await LifecycleVersionAsync(factory, imageIntakeId),
                actor, $"web-test-claim:{Guid.NewGuid():N}"),
            CancellationToken.None);
    }

    private static async Task<CaseEditRequestSnapshot> RaiseRequestAsync(
        IntakeWebApplicationFactory factory,
        Guid imageIntakeId,
        long expectedVersion,
        ActionActor actor,
        string operationKey)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var raised = await scope.ServiceProvider.GetRequiredService<IEditScopeRequests>().RaiseRequestAsync(
            new(EditScopeKind.ImageIntake, imageIntakeId, expectedVersion, actor, operationKey),
            CancellationToken.None);
        Assert.Equal(CaseEditRequestOutcome.Pending, raised.Outcome);
        return Assert.IsType<CaseEditRequestSnapshot>(raised.Request);
    }

    private static async Task<long> LifecycleVersionAsync(IntakeWebApplicationFactory factory, Guid imageIntakeId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return Assert.IsType<ImageIntakeDetail>(await scope.ServiceProvider
            .GetRequiredService<IImageIntakeQueries>()
            .GetAsync(imageIntakeId, CancellationToken.None)).LifecycleVersion;
    }

    private static async Task<string> ResumeEditAsync(HttpClient client, Guid imageIntakeId, long expectedVersion)
    {
        using var response = await client.PostAsync(
            $"/VehicleImages/{imageIntakeId:D}?handler=Edit",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = await IntakeWebDriver.GetAntiforgeryTokenAsync(client),
                ["expectedVersion"] = expectedVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["takeOver"] = "true"
            }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    /// <summary>A post the page's script makes: the fetch marker, so the handler answers JSON or 204.</summary>
    private static async Task<HttpResponseMessage> PostFetchAsync(
        HttpClient client,
        Guid imageIntakeId,
        string handler,
        Dictionary<string, string> fields)
    {
        fields["__RequestVerificationToken"] = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"/VehicleImages/{imageIntakeId:D}?handler={handler}")
        {
            Content = new FormUrlEncodedContent(fields)
        };
        request.Headers.Add("X-Requested-With", "fetch");
        return await client.SendAsync(request);
    }

    /// <summary>
    /// The Principal fact is always drawn. The absent state is exactly
    /// `Not known` — never an empty value and never one of the alternates the
    /// rest of the product does not use.
    /// </summary>
    private static void AssertPrincipalFact(string html, string expected)
    {
        // v26: the Principal reads in the record's ribbon.
        var match = Regex.Match(
            html,
            "data-image-principal>(?<value>[^<]*)</span>");
        Assert.True(match.Success, "The Principal fact was not rendered.");
        Assert.Equal(expected, match.Groups["value"].Value.Trim());
        if (expected == "Not known")
        {
            foreach (var alternate in new[] { "None", "Unknown", "Unassigned" })
            {
                Assert.NotEqual(alternate, match.Groups["value"].Value.Trim());
            }
        }
    }

    private static string BackToCasesHref(string html)
    {
        foreach (Match link in Regex.Matches(
            html,
            "<a\\b[^>]*href=\"(?<href>[^\"]*)\"[^>]*>(?<body>.*?)</a>",
            RegexOptions.Singleline | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1)))
        {
            if (link.Groups["body"].Value.Contains("<span>Back to Cases</span>", StringComparison.Ordinal))
            {
                return WebUtility.HtmlDecode(link.Groups["href"].Value);
            }
        }

        Assert.Fail("The Back to Cases link must be rendered.");
        return string.Empty;
    }
}

internal static class MultiFormatFixture
{
    public const string TinyPngBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";

    /// <summary>
    /// A 640x480 picture, large enough to pass the photograph rule when it
    /// arrives attached to or inline in an e-mail; a different seed gives
    /// different bytes and a different picture.
    /// </summary>
    public static byte[] Photograph(int seed, SKEncodedImageFormat format = SKEncodedImageFormat.Jpeg)
    {
        using var bitmap = new SKBitmap(640, 480, SKColorType.Rgba8888, SKAlphaType.Opaque);
        for (var y = 0; y < 480; y++)
        {
            for (var x = 0; x < 640; x++)
            {
                bitmap.SetPixel(x, y, new SKColor((byte)(x * 255 / 639), (byte)(y * 255 / 479), (byte)(seed * 37)));
            }
        }

        using var encoded = bitmap.Encode(format, 90);
        return encoded.ToArray();
    }
}

internal static class ImageIntakeTestData
{
    /// <summary>
    /// Runs the queued Vehicle images custody the Worker would run: a
    /// registered record's photographs are read from its own folder, never
    /// from a holding copy (operator, 23 September 2026).
    /// </summary>
    public static Task ProcessImageCaseCustodyAsync(IntakeWebApplicationFactory factory) =>
        ProcessCustodyAsync(factory, ExternalWorkKinds.CreateImageCaseCustody);

    /// <summary>
    /// Runs every queued custody operation of one kind as the Worker would:
    /// the test host discards the queue publication.
    /// </summary>
    public static async Task ProcessCustodyAsync(IntakeWebApplicationFactory factory, string kind)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        Guid[] workIds;
        await using (var context = await (await factory.DatabaseAsync).CreateContextAsync())
        {
            workIds = await context.ExternalWorkItems.AsNoTracking()
                .Where(item => item.Kind == kind)
                .Select(item => item.Id)
                .ToArrayAsync();
        }
        Assert.NotEmpty(workIds);
        foreach (var workId in workIds)
        {
            await scope.ServiceProvider.GetRequiredService<IProcessQueuedCustody>()
                .ExecuteAsync(workId, CancellationToken.None);
        }
    }

    /// <summary>
    /// Inserts one principal with the given code and active flag, together
    /// with the organization and sequence lineage its foreign keys require.
    /// The remaining principal columns all carry database defaults, so this
    /// six-column insert is complete.
    /// </summary>
    public static async Task<Guid> SeedPrincipalAsync(
        IServiceProvider services,
        string code,
        bool isActive = true)
    {
        await using var scope = services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var organizationId = Guid.NewGuid();
        var lineageId = Guid.NewGuid();
        var principalId = Guid.NewGuid();
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO [Organizations] ([Role], [Id], [Name], [Version])
            VALUES (N'principal', {organizationId}, {$"Fixture organization {code}"}, 0)
            """);
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO [PrincipalSequenceLineages] ([Id], [CreatedAtUtc])
            VALUES ({lineageId}, {DateTimeOffset.UtcNow})
            """);
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO [Principals]
                ([Id], [OrganizationId], [Code], [SequenceLineageId], [IsActive], [Version])
            VALUES ({principalId}, {organizationId}, {code}, {lineageId}, {isActive}, 0)
            """);
        return principalId;
    }

    /// <summary>
    /// Uploads a QDOS instruction email carrying the given registration and
    /// claim number, processes it, and promotes its allocated case: a real
    /// case (with a real origin receipt) reachable by case search.
    /// </summary>
    public static async Task<Guid> SeedInstructionCaseAsync(
        Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory,
        HttpClient client,
        string registration,
        string claimNumber,
        bool imagesComplete = true,
        IEnumerable<string>? additionalLines = null)
    {
        var email = IntakeTestEvidence.CreateEmail(
            $"case-{claimNumber.ToLowerInvariant()}.eml",
            "Please see the attached instruction.",
            attachments:
            [
                ("instruction.pdf", "application/pdf",
                    IntakeTestEvidence.CreateDefinitiveQdosInstructionDocument(
                        claimantName: "Fixture Claimant", claimNumber: claimNumber, registration: registration,
                        additionalLines: additionalLines))
            ]);
        var upload = await IntakeWebDriver.UploadAndProcessAsync(
            factory, client, email.FileName, email.MediaType, email.Content);
        var receiptId = IntakeWebDriver.ReceiptId(upload);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var receipt = await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(receiptId, CancellationToken.None);
            Assert.NotNull(receipt);
            var allocation = await scope.ServiceProvider.GetRequiredService<IAllocateIntake>()
                .AttemptStaffCreateAsync(
                    new(
                        receipt!.Id,
                        receipt.Version,
                        ActionActor.Staff(
                            DevelopmentOfflineIdentity.AdministratorId,
                            [StaffRole.Administrator]),
                        $"image-intake-test-seed:{receipt.Id:N}",
                        receipt.MailClassificationDecision?.CaseType ?? CaseType.Inspection,
                        receipt.InstructionDraft?.SuggestedPrincipalCode ?? QdosPrincipal.Code,
                        new(InstructionComplete: true, ImagesComplete: imagesComplete),
                        null,
                        receipt.InstructionDraft?.InspectionDate),
                    CancellationToken.None);
            Assert.Equal(IntakeAllocationProjectionStatus.Succeeded, allocation.State.Status);
        }
        return await PromoteAllocatedCaseAsync(
            factory.Services,
            receiptId,
            imagesComplete ? nameof(CaseLifecycleState.Review) : nameof(CaseLifecycleState.NotReady));
    }

    /// <summary>
    /// Finds the case that processing allocated for a receipt and moves it to
    /// the workflow state a test needs.
    /// </summary>
    public static async Task<Guid> PromoteAllocatedCaseAsync(
        IServiceProvider services,
        Guid originReceiptId,
        string workflowState)
    {
        await using var scope = services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider
            .GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<
                Pegasus.Infrastructure.Persistence.PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var connection = Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.GetDbConnection(context.Database);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT CaseId FROM CaseIntakeLinks WHERE IntakeReceiptId = @receiptId";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@receiptId";
        parameter.Value = originReceiptId;
        command.Parameters.Add(parameter);
        var caseId = await command.ExecuteScalarAsync();
        var caseIdValue = Assert.IsType<Guid>(caseId);

        await Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.ExecuteSqlInterpolatedAsync(
            context.Database,
            $"UPDATE CaseWorkflows SET State = {workflowState} WHERE CaseId = {caseIdValue}");
        return caseIdValue;
    }

    public static async Task<Guid> SeedCaseAsync(
        IServiceProvider services,
        Guid originReceiptId,
        string reference,
        string workflowState)
    {
        await using var scope = services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider
            .GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<
                Pegasus.Infrastructure.Persistence.PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var organizationId = Guid.NewGuid();
        var lineageId = Guid.NewGuid();
        var principalId = Guid.NewGuid();
        var caseId = Guid.NewGuid();
        var now = new DateTimeOffset(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);

        await Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.ExecuteSqlInterpolatedAsync(
            context.Database,
            $"INSERT INTO Organizations (Role, Id, Name, Version) VALUES (N'principal', {organizationId}, {$"Auto provider {reference}"}, {0L})");
        await Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.ExecuteSqlInterpolatedAsync(
            context.Database,
            $"INSERT INTO PrincipalSequenceLineages (Id, CreatedAtUtc) VALUES ({lineageId}, {now})");
        await Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.ExecuteSqlInterpolatedAsync(
            context.Database,
            $"INSERT INTO Principals (Id, OrganizationId, Code, SequenceLineageId, IsActive, Version) VALUES ({principalId}, {organizationId}, {reference}, {lineageId}, {true}, {0L})");
        await Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.ExecuteSqlInterpolatedAsync(
            context.Database,
            $"INSERT INTO Cases (Id, PrincipalId, SequenceLineageId, Year, Sequence, Reference, Type, InitialState, CustodyState, OriginIntakeReceiptId, InstructionComplete, ImagesComplete, CreatedAtUtc, Version, ConcurrencyToken) VALUES ({caseId}, {principalId}, {lineageId}, {2031}, {1}, {reference}, {"inspection"}, {"not_ready"}, {"pending"}, {originReceiptId}, {true}, {true}, {now}, {0L}, {Guid.NewGuid()})");
        await CaseWorkFixture.InsertPrimaryWorksAsync(context);
        await Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.ExecuteSqlInterpolatedAsync(
            context.Database,
            $"INSERT INTO CaseWorkflows (CaseId, State, Version, ConcurrencyToken) VALUES ({caseId}, {workflowState}, {0L}, {Guid.NewGuid()})");
        await Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.ExecuteSqlInterpolatedAsync(
            context.Database,
            $"INSERT INTO CaseDataSnapshots (WorkId, OriginIntakeReceiptId, OriginSourceChannel, OriginExternalReceiptToken, OriginSourceHash, OriginReceivedAtUtc, SourceReaderKey, SourceReaderVersion, ExtractionPolicyKey, ExtractionPolicyVersion, CompletenessPolicyKey, CompletenessPolicyVersion, CompletenessPolicySatisfied, AcceptedAtUtc) VALUES ({caseId}, {originReceiptId}, {"manual_upload"}, {reference}, {1.ToString("X64", System.Globalization.CultureInfo.InvariantCulture)}, {now}, {"image-intake-test-reader"}, {"1"}, {"image-intake-fixture"}, {1}, {reference}, {1}, {true}, {now})");
        return caseId;
    }
}
