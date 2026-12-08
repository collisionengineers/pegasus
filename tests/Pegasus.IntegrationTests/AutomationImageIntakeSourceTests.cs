using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.WhatsApp;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Authentication;
using Pegasus.Web.Mcp;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The Vehicle images getter carries a record's Image Source only for a
/// caller that also holds the WhatsApp scope, and only where the reader's
/// token is configured: the source is read from the chats, so the intake
/// scope alone never reaches them.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class AutomationImageIntakeSourceTests
{
    private const string ChatJid = "447700900125@s.whatsapp.net";
    private static readonly DateTimeOffset At = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task TheVehicleImagesGetterCarriesTheImageSourceOnlyUnderTheWhatsAppScope()
    {
        using var baseFactory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        using var factory = baseFactory.WithWebHostBuilder(builder => Configure(builder, "test-image-source-mcp-token"));
        using var staff = IntakeWebDriver.CreateClient(factory);
        using var client = factory.CreateClient();
        var (recordId, unidentifiedReference) = await ArrangeWhatsAppRecordAsync(factory, staff);

        var intakeOnly = await RequestTokenAsync(client, AutomationMcp.IntakeScope);
        using (var response = await PostMcpAsync(
            client, intakeOnly, ToolCallPayload(1, "pegasus_image_intake_get", new { imageIntakeId = recordId })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal("AB12CDE-01", detail.GetProperty("reference").GetString());
            Assert.False(HasSource(detail), "The intake scope alone must not read the chat.");
        }

        using (var response = await PostMcpAsync(
            client, intakeOnly, ToolCallPayload(2, "pegasus_unidentified_get", new { reference = unidentifiedReference })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal(unidentifiedReference, detail.GetProperty("item").GetProperty("reference").GetString());
            Assert.False(HasSource(detail), "The intake scope alone must not read the chat.");
        }

        var both = await RequestTokenAsync(client, AutomationMcp.IntakeScope + " " + AutomationMcp.WhatsAppScope);
        using (var response = await PostMcpAsync(
            client, both, ToolCallPayload(3, "pegasus_image_intake_get", new { imageIntakeId = recordId })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.True(HasSource(detail));
            var source = detail.GetProperty("imageSource");
            Assert.Equal("Oakwood Repairs", source.GetProperty("chatName").GetString());
            Assert.Equal(["Sam"], source.GetProperty("senders").EnumerateArray().Select(item => item.GetString()!).ToArray());
            var contact = Assert.Single(source.GetProperty("contacts").EnumerateArray());
            Assert.Equal("Principal", contact.GetProperty("role").GetString());
            Assert.Equal(
                "QDOS",
                Assert.Single(source.GetProperty("suggestedPrincipals").EnumerateArray()).GetProperty("code").GetString());
        }

        // The Unidentified getter has its own gate: under the same grant it
        // carries the source of the group's chat, with both members' senders.
        using (var response = await PostMcpAsync(
            client, both, ToolCallPayload(4, "pegasus_unidentified_get", new { reference = unidentifiedReference })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.True(HasSource(detail));
            var source = detail.GetProperty("imageSource");
            Assert.Equal("Oakwood Repairs", source.GetProperty("chatName").GetString());
            // Both members were Pat's; Sam's message is the Vehicle images record's, not this item's.
            Assert.Equal(["Pat"], source.GetProperty("senders").EnumerateArray().Select(item => item.GetString()!).ToArray());
            Assert.Equal(
                "QDOS",
                Assert.Single(source.GetProperty("suggestedPrincipals").EnumerateArray()).GetProperty("code").GetString());
        }
    }

    [Fact]
    public async Task WithNoReaderTokenConfiguredNoScopeReadsTheChat()
    {
        using var baseFactory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        using var factory = baseFactory.WithWebHostBuilder(builder => Configure(builder, bridgeToken: null));
        using var staff = IntakeWebDriver.CreateClient(factory);
        using var client = factory.CreateClient();
        var (recordId, unidentifiedReference) = await ArrangeWhatsAppRecordAsync(factory, staff);

        var both = await RequestTokenAsync(client, AutomationMcp.IntakeScope + " " + AutomationMcp.WhatsAppScope);
        using (var response = await PostMcpAsync(
            client, both, ToolCallPayload(1, "pegasus_image_intake_get", new { imageIntakeId = recordId })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal("AB12CDE-01", detail.GetProperty("reference").GetString());
            Assert.False(HasSource(detail));
        }

        using (var response = await PostMcpAsync(
            client, both, ToolCallPayload(2, "pegasus_unidentified_get", new { reference = unidentifiedReference })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.False(HasSource(detail), "With no reader configured no scope reads the chat.");
        }
    }

    [Fact]
    public async Task UnidentifiedGetterCarriesChatRegistrationsAndPlateFirstPrefillOnlyUnderWhatsAppScope()
    {
        using var baseFactory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        using var factory = baseFactory.WithWebHostBuilder(builder => Configure(builder, "test-unidentified-chat-mcp-token"));
        using var staff = IntakeWebDriver.CreateClient(factory);
        using var client = factory.CreateClient();
        var (recordId, unidentifiedReference) = await ArrangeWhatsAppRecordAsync(factory, staff);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            await services.GetRequiredService<IWhatsAppStore>().ApplyBatchAsync("default",
                new(
                    Guid.NewGuid(), false, At.AddMinutes(5),
                    new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 2, 0, 0, 0, null, false, At.AddMinutes(5), 1),
                    null,
                    [new WhatsAppChatInput(ChatJid, "Oakwood Repairs", false, null, null, null, null, null, false, At.AddMinutes(5), 0, 0, null, false, false)],
                    null,
                    [
                        Message("chat-vrm-in", "Pat") with { TimestampUtc = At.AddMinutes(5), Body = "Car is XY34 ZZZ" },
                        Message("chat-vrm-out", "Pat") with { TimestampUtc = At.AddMinutes(20), Body = "Other car ZZ99 ZZZ" }
                    ],
                    null, null, null),
                WhatsAppOwnNumbers.None,
                At.AddMinutes(5),
                CancellationToken.None);
        }

        // Intake-only scope: no imageSource, suggestedRegistration stays null (no chat leakage).
        var intakeOnly = await RequestTokenAsync(client, AutomationMcp.IntakeScope);
        using (var response = await PostMcpAsync(
            client, intakeOnly, ToolCallPayload(10, "pegasus_unidentified_get", new { reference = unidentifiedReference })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.False(HasSource(detail));
            Assert.Equal(JsonValueKind.Null, detail.GetProperty("suggestedRegistration").ValueKind);
        }

        // Both scopes: Vehicle images getter omits chatRegistrations/registrationMessages; Unidentified getter returns them + chat prefill.
        var both = await RequestTokenAsync(client, AutomationMcp.IntakeScope + " " + AutomationMcp.WhatsAppScope);
        using (var response = await PostMcpAsync(
            client, both, ToolCallPayload(11, "pegasus_image_intake_get", new { imageIntakeId = recordId })))
        {
            var detail = await ReadStructuredContentAsync(response);
            var source = detail.GetProperty("imageSource");
            Assert.True(
                !source.TryGetProperty("chatRegistrations", out var cr) || cr.ValueKind == JsonValueKind.Null,
                "pegasus_image_intake_get should not emit chatRegistrations.");
        }

        using (var response = await PostMcpAsync(
            client, both, ToolCallPayload(12, "pegasus_unidentified_get", new { reference = unidentifiedReference })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal("XY34ZZZ", detail.GetProperty("suggestedRegistration").GetString());
            var source = detail.GetProperty("imageSource");
            Assert.Equal(
                ["XY34ZZZ"],
                source.GetProperty("chatRegistrations").EnumerateArray().Select(item => item.GetString()!).ToArray());
            var message = Assert.Single(source.GetProperty("registrationMessages").EnumerateArray());
            Assert.Equal("Car is XY34 ZZZ", message.GetProperty("text").GetString());
        }

        // Add one pending plate reading -> plate wins (plate first); add a second -> conflicting plates stay null.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            var item = await services.GetRequiredService<IUnidentifiedStore>()
                .GetByReferenceAsync(unidentifiedReference, CancellationToken.None);
            var staffActor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
            var itemContext = await services.GetRequiredService<GetUnidentifiedItemContext>()
                .ExecuteAsync(staffActor, item!.Id, CancellationToken.None);
            var firstReceipt = itemContext!.MemberReceipts[0];
            var firstPhoto = InstructionEvidenceImages.Select(firstReceipt.AssetRecords)[0];
            await services.GetRequiredService<IVrmSuggestionStore>().RecordAsync(
                new ImageVrmSuggestionDraft(
                    firstReceipt.Id, firstPhoto.Id, firstPhoto.StorageKey, firstPhoto.ContentHash,
                    "test-engine", "1", "test-models", VrmRecognitionOutcomeKind.Suggested,
                    "CD56EFG", 0.95, null, null, $"mcp-vrm-1:{firstReceipt.Id:N}"),
                CancellationToken.None);
        }

        using (var response = await PostMcpAsync(
            client, both, ToolCallPayload(13, "pegasus_unidentified_get", new { reference = unidentifiedReference })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal("CD56EFG", detail.GetProperty("suggestedRegistration").GetString());
        }

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            var item = await services.GetRequiredService<IUnidentifiedStore>()
                .GetByReferenceAsync(unidentifiedReference, CancellationToken.None);
            var staffActor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
            var itemContext = await services.GetRequiredService<GetUnidentifiedItemContext>()
                .ExecuteAsync(staffActor, item!.Id, CancellationToken.None);
            var secondReceipt = itemContext!.MemberReceipts[1];
            var secondPhoto = InstructionEvidenceImages.Select(secondReceipt.AssetRecords)[0];
            await services.GetRequiredService<IVrmSuggestionStore>().RecordAsync(
                new ImageVrmSuggestionDraft(
                    secondReceipt.Id, secondPhoto.Id, secondPhoto.StorageKey, secondPhoto.ContentHash,
                    "test-engine", "1", "test-models", VrmRecognitionOutcomeKind.Suggested,
                    "MN78PQR", 0.95, null, null, $"mcp-vrm-2:{secondReceipt.Id:N}"),
                CancellationToken.None);
        }

        using (var response = await PostMcpAsync(
            client, both, ToolCallPayload(14, "pegasus_unidentified_get", new { reference = unidentifiedReference })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal(JsonValueKind.Null, detail.GetProperty("suggestedRegistration").ValueKind);
        }
    }

    private static bool HasSource(JsonElement detail) =>
        detail.TryGetProperty("imageSource", out var source) && source.ValueKind == JsonValueKind.Object;

    /// <summary>The gated /mcp host, with the reader's token set or left out.</summary>
    private static void Configure(IWebHostBuilder builder, string? bridgeToken)
    {
        builder.UseSetting("Features:AutomationMcp", "true");
        builder.UseSetting("AutomationMcp:UseDevelopmentKeys", "true");
        builder.UseSetting("AutomationMcp:ClientId", ClientId);
        builder.UseSetting("AutomationMcp:ClientSecret", ClientSecret);
        builder.UseSetting("AutomationMcp:PublicOrigin", "http://localhost/");
        builder.UseSetting("AutomationMcp:RedirectUris", ConnectorRedirectUri);
        builder.UseSetting("AutomationMcp:RegistrationCacheSeconds", "0");
        if (bridgeToken is not null)
        {
            builder.UseSetting("WhatsApp:Readers:office1:Token", bridgeToken);
        }
    }

    /// <summary>
    /// A Vehicle images record whose origin receipt is a WhatsApp burst's
    /// member (the message keeps the member token, the chat is confirmed to
    /// the QDOS Principal's organisation, and the sender is Sam), and an
    /// Unidentified group of two images that came from the same chat (Pat sent
    /// them): the record's id and the item's reference.
    /// </summary>
    private static async Task<(Guid RecordId, string UnidentifiedReference)> ArrangeWhatsAppRecordAsync(
        WebApplicationFactory<Program> factory,
        HttpClient staff)
    {
        var upload = await IntakeWebDriver.UploadAndProcessAsync(
            factory, staff, "vehicle.png", "image/png",
            Convert.FromBase64String(MultiFormatFixture.TinyPngBase64), Guid.NewGuid().ToString("N"));
        var receiptId = IntakeWebDriver.ReceiptId(upload);
        var form = await IntakeWebDriver.GetUploadFormTokensAsync(staff);
        var groupUpload = await IntakeWebDriver.PostUploadManyAsync(
            staff,
            form.AntiforgeryToken,
            form.ExternalReceiptToken,
            [
                ("overview.png", "image/png", Convert.FromBase64String(MultiFormatFixture.TinyPngBase64)),
                ("close-up.png", "image/png", Convert.FromBase64String(MultiFormatFixture.TinyPngBase64))
            ]);
        var groupId = Guid.Parse(groupUpload.Location!.OriginalString.Split('/').Last());
        await IntakeWebDriver.ProcessQueuedAsync(factory, groupUpload);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var origin = await services.GetRequiredService<IImageIntakeOriginResolver>()
            .ResolveOriginAsync(receiptId, CancellationToken.None);
        await services.GetRequiredService<IRegisterImageIntake>().ExecuteAsync(
            new(
                origin!,
                "AB12CDE",
                ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]),
                "image-source-register",
                "Staff read the registration from the retained image."),
            CancellationToken.None);
        var recordId = (await services.GetRequiredService<IImageIntakeQueries>()
            .GetByOriginReceiptAsync(receiptId, CancellationToken.None))!.Record.Id;

        // The group is an open Unidentified item of two members; it came from
        // the chat, so its channel and its members' tokens say so.
        await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(services);
        var item = Assert.IsType<UnidentifiedItem>(
            await services.GetRequiredService<IUnidentifiedStore>().GetByOriginAsync(
                UnidentifiedOrigin.SubmissionGroup(groupId), CancellationToken.None));
        var staffActor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
        var itemContext = await services.GetRequiredService<GetUnidentifiedItemContext>()
            .ExecuteAsync(staffActor, item.Id, CancellationToken.None);
        var itemReceipts = itemContext!.MemberReceipts.Select(receipt => receipt.Id).ToArray();
        await services.GetRequiredService<IWhatsAppStore>().ApplyBatchAsync("default",
            new(
                Guid.NewGuid(), false, At,
                new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 1, 0, 0, 0, null, false, At, 1),
                null,
                [new WhatsAppChatInput(ChatJid, "Oakwood Repairs", false, null, null, null, null, null, false, At, 0, 0, null, false, false)],
                null,
                [Message("m-record", "Sam"), Message("m-member-1", "Pat"), Message("m-member-2", "Pat")],
                null, null, null),
            WhatsAppOwnNumbers.None,
            At,
            CancellationToken.None);
        var dbFactory = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using (var context = await dbFactory.CreateDbContextAsync())
        {
            // The member tokens as production names them: the record's burst and the
            // item's two-member burst, each from its first message's id.
            var ids = (await context.Set<RetainedWhatsAppMessageEntity>()
                    .Where(message => message.ProviderMessageId == "m-record" || message.ProviderMessageId == "m-member-1" || message.ProviderMessageId == "m-member-2")
                    .Select(message => new { message.ProviderMessageId, message.Id })
                    .ToListAsync(CancellationToken.None))
                .ToDictionary(message => message.ProviderMessageId!, message => message.Id);
            var memberToken = WhatsAppBurstIntake.GroupToken(ids["m-record"]);
            var itemTokens = new[]
            {
                (Receipt: itemReceipts[0], Token: WhatsAppBurstIntake.GroupToken(ids["m-member-1"])),
                (Receipt: itemReceipts[1], Token: WhatsAppBurstIntake.MemberToken(ids["m-member-1"], 1))
            };
            await context.Database.ExecuteSqlAsync(
                $"UPDATE RetainedWhatsAppMessages SET MediaBurstKey = {memberToken} WHERE ProviderMessageId = 'm-record'");
            await context.Database.ExecuteSqlAsync(
                $"UPDATE RetainedWhatsAppMessages SET MediaBurstKey = {itemTokens[0].Token} WHERE ProviderMessageId = 'm-member-1'");
            await context.Database.ExecuteSqlAsync(
                $"UPDATE RetainedWhatsAppMessages SET MediaBurstKey = {itemTokens[1].Token} WHERE ProviderMessageId = 'm-member-2'");

            await context.Database.ExecuteSqlAsync(
                $"UPDATE IntakeSubmissionGroups SET SourceChannel = N'whatsapp' WHERE Id = {groupId}");
            foreach (var member in itemTokens)
            {
                await context.Database.ExecuteSqlAsync(
                    $"UPDATE IntakeReceipts SET SourceChannel = N'whatsapp', ExternalReceiptToken = {member.Token} WHERE Id = {member.Receipt}");
            }

            var chat = await context.Set<WhatsAppChatEntity>().AsNoTracking().SingleAsync(row => row.ChatJid == ChatJid);
            var qdos = await SeededPrincipals.QdosAsync(context);
            context.Add(new WhatsAppChatContactLinkEntity
            {
                Id = Guid.NewGuid(), ChatId = chat.Id, OrganizationId = qdos.OrganizationId,
                State = WhatsAppLinkStates.Confirmed, EvidenceKind = WhatsAppLinkEvidence.Staff,
                CreatedAtUtc = At, OperationKey = "image-source-" + receiptId.ToString("N"), Version = 1
            });
            await context.SaveChangesAsync();
            await context.Database.ExecuteSqlAsync(
                $"UPDATE IntakeReceipts SET SourceChannel = N'whatsapp', ExternalReceiptToken = {memberToken} WHERE Id = {receiptId}");
            await context.Database.ExecuteSqlAsync(
                $"UPDATE ImageIntakes SET SourceChannel = N'whatsapp', ExternalReceiptToken = {memberToken} WHERE Id = {recordId}");
        }

        return (recordId, item.Reference);
    }

    private static WhatsAppMessageInput Message(string id, string sender) =>
        new(
            id, null, ChatJid, false, null, sender, null, At, "chat", null, null, false, "photos of the car", null, null,
            null, null, null, false, null, null, null, null, null, null, null, null, null);
}
