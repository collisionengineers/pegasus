using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.WhatsApp;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Mcp;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Caller evidence for the record pages' shared Notes, History and
/// Correspondence, and the Vehicle images record's registration correction:
/// the same timeline store, note command, correspondence read and Core
/// command the pages use (<see cref="ImageIntakeWebTests"/>,
/// <see cref="UnidentifiedRecordWebTests"/>,
/// <see cref="PreCaseImagePreparationWebTests"/>), through the gated /mcp
/// host under <c>automation.intake</c>. The retained e-mail is carried only
/// under the Mail scope and the WhatsApp conversation only under the
/// WhatsApp scope.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class AutomationIntakeRecordIngressTests
{
    private const string ChatJid = "447700900127@s.whatsapp.net";

    private static readonly DateTimeOffset At = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task TheActorReadsTheRecordAddsOneNoteAndIsRefusedOnceItIsClosed()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        using var mcpFactory = WithAutomationMcp(factory);
        using var staff = IntakeWebDriver.CreateClient(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.IntakeScope);
        var (imageIntakeId, version, _) = await RegisterRecordAsync(mcpFactory, staff, client, token, "record-notes");

        var casesOnly = await RequestTokenAsync(client, AutomationMcp.CasesScope);
        foreach (var (rpcId, tool) in new[] { (1, "pegasus_intake_record_get"), (2, "pegasus_intake_record_note_add") })
        {
            using var denied = await PostMcpAsync(client, casesOnly, ToolCallPayload(rpcId, tool, new
            {
                recordKind = "ImageIntake",
                recordId = imageIntakeId,
                note = "Not ours.",
                operationKey = "mcp:record-note-scope"
            }));
            await AssertScopeDeniedAsync(denied, AutomationMcp.IntakeScope);
        }
        Assert.Equal(2, await CountScopeDenialsAsync(factory));

        // The record as its page shows it: open, so Add note is offered; the
        // intake scope alone reads neither the e-mail nor the chat.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_intake_record_get", new
        {
            recordKind = "ImageIntake",
            recordId = imageIntakeId
        })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal("ImageIntake", detail.GetProperty("recordKind").GetString());
            Assert.Equal(imageIntakeId, detail.GetProperty("recordId").GetGuid());
            Assert.Equal("EF56GHI-01", detail.GetProperty("reference").GetString());
            Assert.Equal("AwaitingInstruction", detail.GetProperty("state").GetString());
            Assert.True(detail.GetProperty("canAddNote").GetBoolean());
            Assert.Equal(0, detail.GetProperty("notes").GetProperty("total").GetInt32());
            Assert.Equal(1, detail.GetProperty("notes").GetProperty("page").GetInt32());
            var events = detail.GetProperty("history").GetProperty("items").EnumerateArray().ToArray();
            Assert.Contains(events, entry => entry.GetProperty("image").ValueKind == JsonValueKind.Object
                && entry.GetProperty("image").GetProperty("eventType").GetString() == "image_intake_registered");
            Assert.Equal(JsonValueKind.Null, detail.GetProperty("mail").ValueKind);
            Assert.Equal(JsonValueKind.Null, detail.GetProperty("chat").ValueKind);
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_intake_record_note_add", new
        {
            recordKind = "ImageIntake",
            recordId = imageIntakeId,
            note = "  Checked the photographs.  ",
            operationKey = "mcp:record-note"
        })))
        {
            var detail = await ReadStructuredContentAsync(response);
            var note = Assert.Single(detail.GetProperty("notes").GetProperty("items").EnumerateArray());
            Assert.Equal("Checked the photographs.", note.GetProperty("note").GetString());
            Assert.Equal("Automation", note.GetProperty("actorKind").GetString());
            Assert.Equal("pegasus-automation", note.GetProperty("actorSubjectId").GetString());
            Assert.False(note.GetProperty("viaConnector").GetBoolean());
            Assert.Equal(JsonValueKind.Null, note.GetProperty("unidentifiedReference").ValueKind);
            Assert.Equal(1, detail.GetProperty("notes").GetProperty("total").GetInt32());
        }

        // A note needs no lease and changes neither the record's version nor its
        // place in the queue; the same key with the same note adds nothing again.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_intake_record_note_add", new
        {
            recordKind = "ImageIntake",
            recordId = imageIntakeId,
            note = "Checked the photographs.",
            operationKey = "mcp:record-note"
        })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal(1, detail.GetProperty("notes").GetProperty("total").GetInt32());
        }

        foreach (var (rpcId, note, refusal) in new[]
        {
            (6, "A different note under the same key.", "This operation key is already associated with a different note."),
            (7, "   ", "A note is required.")
        })
        {
            using var refused = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_intake_record_note_add", new
            {
                recordKind = "ImageIntake",
                recordId = imageIntakeId,
                note,
                operationKey = rpcId == 6 ? "mcp:record-note" : "mcp:record-note-blank"
            }));
            Assert.Contains(refusal, await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(8, "pegasus_image_intake_get", new { imageIntakeId })))
        {
            Assert.Equal(version, (await ReadStructuredContentAsync(response)).GetProperty("version").GetInt64());
        }

        // A record that is not there, or a record of the other kind, is refused by name.
        foreach (var (rpcId, recordKind, recordId, refusal) in new (int RpcId, string RecordKind, Guid RecordId, string Refusal)[]
        {
            (9, "ImageIntake", Guid.NewGuid(), "The Image Intake record was not found."),
            (10, "Unidentified", imageIntakeId, "The Unidentified item was not found.")
        })
        {
            using var refused = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_intake_record_get", new
            {
                recordKind,
                recordId
            }));
            Assert.Contains(refusal, await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        using (var closed = await PostMcpAsync(client, token, ToolCallPayload(11, "pegasus_image_intake_action", new
        {
            imageIntakeId,
            action = "close",
            expectedVersion = version,
            reason = "The images belong to no instruction.",
            operationKey = "mcp:record-note-close"
        })))
        {
            Assert.Equal("StaffClosed", (await ReadStructuredContentAsync(closed)).GetProperty("state").GetString());
        }

        // Closure leaves the notes readable, without the form.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(12, "pegasus_intake_record_get", new
        {
            recordKind = "ImageIntake",
            recordId = imageIntakeId
        })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal("StaffClosed", detail.GetProperty("state").GetString());
            Assert.False(detail.GetProperty("canAddNote").GetBoolean());
            Assert.Equal("Checked the photographs.", Assert.Single(detail.GetProperty("notes").GetProperty("items").EnumerateArray())
                .GetProperty("note").GetString());
        }

        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(13, "pegasus_intake_record_note_add", new
        {
            recordKind = "ImageIntake",
            recordId = imageIntakeId,
            note = "Too late.",
            operationKey = "mcp:record-note-closed"
        })))
        {
            Assert.Contains(
                "A terminal Image-initiated Case cannot be changed.",
                await ReadErrorTextAsync(refused),
                StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AnItemsNotesTravelToItsVehicleImagesRecordAndReopeningRestoresAddNote()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine("AB12CDE", confidence: 0.5));
        using var mcpFactory = WithAutomationMcp(factory);
        using var staff = IntakeWebDriver.CreateClient(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.IntakeScope);
        var upload = await IntakeWebDriver.UploadAndProcessAsync(
            mcpFactory,
            staff,
            "vehicle.png",
            "image/png",
            Convert.FromBase64String(MultiFormatFixture.TinyPngBase64),
            Guid.NewGuid().ToString("N"));
        Guid itemId;
        string reference;
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            var item = Assert.IsType<UnidentifiedItem>(await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>()
                .GetByOriginAsync(UnidentifiedOrigin.Receipt(IntakeWebDriver.ReceiptId(upload)), CancellationToken.None));
            itemId = item.Id;
            reference = item.Reference;
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_intake_record_get", new
        {
            recordKind = "Unidentified",
            recordId = itemId
        })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal("Unidentified", detail.GetProperty("recordKind").GetString());
            Assert.Equal(reference, detail.GetProperty("reference").GetString());
            Assert.Equal("Open", detail.GetProperty("state").GetString());
            Assert.True(detail.GetProperty("canAddNote").GetBoolean());
            // History lists the registration reading with the item's events.
            Assert.Contains(
                detail.GetProperty("history").GetProperty("items").EnumerateArray(),
                entry => entry.GetProperty("reading").ValueKind == JsonValueKind.Object
                    && entry.GetProperty("reading").GetProperty("outcome").GetString() == "Suggested");
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_intake_record_note_add", new
        {
            recordKind = "Unidentified",
            recordId = itemId,
            note = "Customer says the car is at Yaxley.",
            operationKey = "mcp:item-note"
        })))
        {
            // On its own record the note is the item's own: it names no other record.
            var note = Assert.Single((await ReadStructuredContentAsync(response)).GetProperty("notes").GetProperty("items").EnumerateArray());
            Assert.Equal("Customer says the car is at Yaxley.", note.GetProperty("note").GetString());
            Assert.Equal(JsonValueKind.Null, note.GetProperty("unidentifiedReference").ValueKind);
        }

        Guid imageIntakeId;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_unidentified_action", new
        {
            reference,
            action = "register_images",
            reason = "The Actor read the registration from the image.",
            vehicleRegistration = "ab12 cde",
            operationKey = "mcp:item-note-register"
        })))
        {
            var registered = await ReadStructuredContentAsync(response);
            imageIntakeId = registered.GetProperty("imageIntakeId").GetGuid();
        }

        // Resolution leaves the item's notes readable, without the form.
        long itemVersion;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_unidentified_get", new { reference })))
        {
            itemVersion = (await ReadStructuredContentAsync(response)).GetProperty("item").GetProperty("version").GetInt64();
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_intake_record_get", new
        {
            recordKind = "Unidentified",
            recordId = itemId
        })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal("Resolved", detail.GetProperty("state").GetString());
            Assert.False(detail.GetProperty("canAddNote").GetBoolean());
            Assert.Equal("Customer says the car is at Yaxley.", Assert.Single(detail.GetProperty("notes").GetProperty("items").EnumerateArray())
                .GetProperty("note").GetString());
        }

        using var refused = await PostMcpAsync(client, token, ToolCallPayload(6, "pegasus_intake_record_note_add", new
        {
            recordKind = "Unidentified",
            recordId = itemId,
            note = "Too late.",
            operationKey = "mcp:item-note-resolved"
        }));
        _ = await ReadErrorTextAsync(refused);

        // Register images shows the item's notes on its Vehicle images record, with
        // the Unidentified reference linking back.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(7, "pegasus_intake_record_get", new
        {
            recordKind = "ImageIntake",
            recordId = imageIntakeId
        })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal("AwaitingInstruction", detail.GetProperty("state").GetString());
            Assert.True(detail.GetProperty("canAddNote").GetBoolean());
            var note = Assert.Single(
                detail.GetProperty("notes").GetProperty("items").EnumerateArray(),
                entry => entry.GetProperty("note").GetString() == "Customer says the car is at Yaxley.");
            Assert.Equal(itemId, note.GetProperty("unidentifiedItemId").GetGuid());
            Assert.Equal(reference, note.GetProperty("unidentifiedReference").GetString());
        }

        using (var reopened = await PostMcpAsync(client, token, ToolCallPayload(8, "pegasus_unidentified_reopen", new
        {
            reference,
            expectedVersion = itemVersion,
            reason = "The registration was wrong.",
            operationKey = "mcp:item-note-reopen"
        })))
        {
            _ = await ReadStructuredContentAsync(reopened);
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(9, "pegasus_intake_record_get", new
        {
            recordKind = "Unidentified",
            recordId = itemId
        })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal("Open", detail.GetProperty("state").GetString());
            Assert.True(detail.GetProperty("canAddNote").GetBoolean());
        }
    }

    [Fact]
    public async Task CorrectRegistrationChangesTheRegistrationAndKeepsTheImageReference()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        using var mcpFactory = WithAutomationMcp(factory);
        using var staff = IntakeWebDriver.CreateClient(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.IntakeScope);
        var principalId = await ImageIntakeTestData.SeedPrincipalAsync(mcpFactory.Services, "IMGMCP");
        var (imageIntakeId, version, _) = await RegisterRecordAsync(mcpFactory, staff, client, token, "registration-correction");

        foreach (var (rpcId, arguments, refusal) in new (int, object, string)[]
        {
            (1, new { imageIntakeId, action = "correct_registration", expectedVersion = version,
                vehicleRegistration = "ab12 cde", reason = "No reason needed.", operationKey = "mcp:correct-with-reason" },
                "correct_registration takes vehicleRegistration and no principalId or reason."),
            (2, new { imageIntakeId, action = "correct_registration", expectedVersion = version,
                vehicleRegistration = "   ", operationKey = "mcp:correct-blank" },
                "A normalized vehicle registration is required."),
            (3, new { imageIntakeId, action = "re_register", expectedVersion = version, operationKey = "mcp:correct-unknown" },
                "action must be set_principal, close or correct_registration.")
        })
        {
            using var refused = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_image_intake_action", arguments));
            Assert.Contains(refusal, await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        // The record moves on by another change, so a correction at the version first
        // read is refused.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_image_intake_action", new
        {
            imageIntakeId,
            action = "set_principal",
            expectedVersion = version,
            principalId,
            operationKey = "mcp:correct-principal"
        })))
        {
            Assert.Equal(version + 1, (await ReadStructuredContentAsync(response)).GetProperty("version").GetInt64());
        }

        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_image_intake_action", new
        {
            imageIntakeId,
            action = "correct_registration",
            expectedVersion = version,
            vehicleRegistration = "ab12 cde",
            operationKey = "mcp:correct-stale"
        })))
        {
            Assert.Contains("not expected version", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        long correctedVersion;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(6, "pegasus_image_intake_action", new
        {
            imageIntakeId,
            action = "correct_registration",
            expectedVersion = version + 1,
            vehicleRegistration = "ab12 cde",
            operationKey = "mcp:correct-registration"
        })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal("AB12CDE", detail.GetProperty("registration").GetString());
            Assert.Equal("EF56GHI-01", detail.GetProperty("reference").GetString());
            correctedVersion = detail.GetProperty("version").GetInt64();
            Assert.Equal(version + 2, correctedVersion);
            var correction = Assert.Single(
                detail.GetProperty("history").GetProperty("items").EnumerateArray(),
                entry => entry.GetProperty("eventType").GetString() == "image_intake_registration_corrected");
            Assert.Equal("Registration corrected from EF56GHI to AB12CDE.", correction.GetProperty("reason").GetString());
            Assert.Equal(version + 1, correction.GetProperty("beforeVersion").GetInt64());
            Assert.Equal(correctedVersion, correction.GetProperty("afterVersion").GetInt64());
        }

        // The record's own timeline shows the same event.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(7, "pegasus_intake_record_get", new
        {
            recordKind = "ImageIntake",
            recordId = imageIntakeId
        })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Contains(
                detail.GetProperty("history").GetProperty("items").EnumerateArray(),
                entry => entry.GetProperty("image").ValueKind == JsonValueKind.Object
                    && entry.GetProperty("image").GetProperty("eventType").GetString() == "image_intake_registration_corrected");
        }

        // A same-value correction leaves the version alone.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(8, "pegasus_image_intake_action", new
        {
            imageIntakeId,
            action = "correct_registration",
            expectedVersion = correctedVersion,
            vehicleRegistration = "AB12 CDE",
            operationKey = "mcp:correct-same"
        })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal(correctedVersion, detail.GetProperty("version").GetInt64());
            Assert.Equal("AB12CDE", detail.GetProperty("registration").GetString());
        }

        using (var closed = await PostMcpAsync(client, token, ToolCallPayload(9, "pegasus_image_intake_action", new
        {
            imageIntakeId,
            action = "close",
            expectedVersion = correctedVersion,
            reason = "The images belong to no instruction.",
            operationKey = "mcp:correct-close"
        })))
        {
            _ = await ReadStructuredContentAsync(closed);
        }

        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(10, "pegasus_image_intake_action", new
        {
            imageIntakeId,
            action = "correct_registration",
            expectedVersion = correctedVersion + 1,
            vehicleRegistration = "cd34 efg",
            operationKey = "mcp:correct-closed"
        })))
        {
            Assert.Contains(
                "A terminal Image-initiated Case cannot be changed.",
                await ReadErrorTextAsync(refused),
                StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task TheRetainedEmailIsCarriedOnlyUnderTheMailScope()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        using var mcpFactory = WithAutomationMcp(factory);
        using var staff = IntakeWebDriver.CreateClient(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var email = IntakeTestEvidence.CreateEmail(
            "vehicle.eml", "Please find attached.", "sender@example.test", "Pictures",
            [("vehicle.jpg", "image/jpeg", MultiFormatFixture.Photograph(42))]);
        var upload = await IntakeWebDriver.UploadAndProcessAsync(mcpFactory, staff, email.FileName, email.MediaType, email.Content);
        Guid itemId;
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            var item = await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>()
                .GetByOriginAsync(UnidentifiedOrigin.Receipt(IntakeWebDriver.ReceiptId(upload)), CancellationToken.None);
            itemId = Assert.IsType<UnidentifiedItem>(item).Id;
        }

        var intakeOnly = await RequestTokenAsync(client, AutomationMcp.IntakeScope);
        using (var response = await PostMcpAsync(client, intakeOnly, ToolCallPayload(1, "pegasus_intake_record_get", new
        {
            recordKind = "Unidentified",
            recordId = itemId
        })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal(JsonValueKind.Null, detail.GetProperty("mail").ValueKind);
            Assert.Equal(JsonValueKind.Null, detail.GetProperty("chat").ValueKind);
        }

        var withMail = await RequestTokenAsync(client, AutomationMcp.IntakeScope + " " + AutomationMcp.MailScope);
        using (var response = await PostMcpAsync(client, withMail, ToolCallPayload(2, "pegasus_intake_record_get", new
        {
            recordKind = "Unidentified",
            recordId = itemId
        })))
        {
            var detail = await ReadStructuredContentAsync(response);
            var mail = detail.GetProperty("mail");
            Assert.Equal(JsonValueKind.Object, mail.ValueKind);
            Assert.NotEqual(Guid.Empty, mail.GetProperty("retainedMessageId").GetGuid());
            Assert.Equal("Pictures", mail.GetProperty("subject").GetString());
        }
    }

    [Fact]
    public async Task TheWhatsAppConversationIsCarriedOnlyUnderTheWhatsAppScopeAndAConfiguredReader()
    {
        using var baseFactory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        using var mcpFactory = WithAutomationMcp(baseFactory).WithWebHostBuilder(builder =>
            builder.UseSetting("WhatsApp:Readers:office1:Token", "test-record-chat-mcp-token"));
        using var staff = IntakeWebDriver.CreateClient(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.IntakeScope);
        var (imageIntakeId, _, receiptId) = await RegisterRecordAsync(mcpFactory, staff, client, token, "record-chat");
        await MakeTheRecordAChatMemberAsync(mcpFactory, imageIntakeId, receiptId);

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_intake_record_get", new
        {
            recordKind = "ImageIntake",
            recordId = imageIntakeId
        })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal(JsonValueKind.Null, detail.GetProperty("chat").ValueKind);
            Assert.Equal(JsonValueKind.Null, detail.GetProperty("mail").ValueKind);
        }

        var withChat = await RequestTokenAsync(client, AutomationMcp.IntakeScope + " " + AutomationMcp.WhatsAppScope);
        using (var response = await PostMcpAsync(client, withChat, ToolCallPayload(3, "pegasus_intake_record_get", new
        {
            recordKind = "ImageIntake",
            recordId = imageIntakeId
        })))
        {
            var detail = await ReadStructuredContentAsync(response);
            var chat = detail.GetProperty("chat");
            Assert.Equal(JsonValueKind.Object, chat.ValueKind);
            var message = Assert.Single(chat.GetProperty("messages").EnumerateArray());
            Assert.Equal("photos of the car", message.GetProperty("body").GetString());
            Assert.Equal("Oakwood Repairs", message.GetProperty("chatName").GetString());
            Assert.Equal("Sam", message.GetProperty("senderName").GetString());
            Assert.Equal(JsonValueKind.Null, chat.GetProperty("next").ValueKind);
            Assert.Equal(JsonValueKind.Null, chat.GetProperty("mergedIntoCaseId").ValueKind);
        }
    }

    /// <summary>
    /// A Vehicle images record the Actor registers from an uploaded photograph,
    /// the version the Actor reads it at, and the receipt it came from.
    /// </summary>
    internal static async Task<(Guid ImageIntakeId, long Version, Guid ReceiptId)> RegisterRecordAsync(
        WebApplicationFactory<Program> mcpFactory,
        HttpClient staff,
        HttpClient client,
        string token,
        string key)
    {
        var upload = await IntakeWebDriver.UploadAndProcessAsync(
            mcpFactory,
            staff,
            "vehicle.png",
            "image/png",
            Convert.FromBase64String(MultiFormatFixture.TinyPngBase64),
            Guid.NewGuid().ToString("N"));
        var receiptId = IntakeWebDriver.ReceiptId(upload);
        long receiptVersion;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_intake_get", new { receiptId })))
        {
            receiptVersion = (await ReadStructuredContentAsync(response)).GetProperty("version").GetInt64();
        }

        Guid imageIntakeId;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_intake_action", new
        {
            receiptId,
            action = "register_images",
            expectedReceiptVersion = receiptVersion,
            vehicleRegistration = "ef56 ghi",
            reason = "Read from the image.",
            operationKey = $"mcp:register-{key}"
        })))
        {
            imageIntakeId = (await ReadStructuredContentAsync(response)).GetProperty("imageIntakeId").GetGuid();
        }

        long version;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_image_intake_get", new { imageIntakeId })))
        {
            version = (await ReadStructuredContentAsync(response)).GetProperty("version").GetInt64();
        }

        return (imageIntakeId, version, receiptId);
    }

    /// <summary>
    /// The record's origin receipt becomes a WhatsApp burst's member, as
    /// production names it: the message keeps the member token, and the chat is
    /// confirmed to the QDOS Principal's organisation.
    /// </summary>
    private static async Task MakeTheRecordAChatMemberAsync(
        WebApplicationFactory<Program> factory,
        Guid imageIntakeId,
        Guid receiptId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await services.GetRequiredService<IWhatsAppStore>().ApplyBatchAsync("default",
            new(
                Guid.NewGuid(), false, At,
                new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 1, 0, 0, 0, null, false, At, 1),
                null,
                [new WhatsAppChatInput(ChatJid, "Oakwood Repairs", false, null, null, null, null, null, false, At, 0, 0, null, false, false)],
                null,
                [Message("m-record", "Sam")],
                null, null, null),
            WhatsAppOwnNumbers.None,
            At,
            CancellationToken.None);
        var dbFactory = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using (var context = await dbFactory.CreateDbContextAsync())
        {
            var messageId = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(message => message.ProviderMessageId == "m-record")
                .Select(message => message.Id)
                .SingleAsync(CancellationToken.None);
            var memberToken = WhatsAppBurstIntake.GroupToken(messageId);
            await context.Database.ExecuteSqlAsync(
                $"UPDATE RetainedWhatsAppMessages SET MediaBurstKey = {memberToken} WHERE ProviderMessageId = 'm-record'");
            await context.Database.ExecuteSqlAsync(
                $"UPDATE IntakeReceipts SET SourceChannel = N'whatsapp', ExternalReceiptToken = {memberToken} WHERE Id = {receiptId}");
            await context.Database.ExecuteSqlAsync(
                $"UPDATE ImageIntakes SET SourceChannel = N'whatsapp', ExternalReceiptToken = {memberToken} WHERE Id = {imageIntakeId}");

            var chat = await context.Set<WhatsAppChatEntity>().AsNoTracking().SingleAsync(row => row.ChatJid == ChatJid);
            var qdos = await SeededPrincipals.QdosAsync(context);
            context.Add(new WhatsAppChatContactLinkEntity
            {
                Id = Guid.NewGuid(), ChatId = chat.Id, OrganizationId = qdos.OrganizationId,
                State = WhatsAppLinkStates.Confirmed, EvidenceKind = WhatsAppLinkEvidence.Staff,
                CreatedAtUtc = At, OperationKey = "record-chat-" + receiptId.ToString("N"), Version = 1
            });
            await context.SaveChangesAsync();
        }
    }

    private static WhatsAppMessageInput Message(string id, string sender) =>
        new(
            id, null, ChatJid, false, null, sender, null, At, "chat", null, null, false, "photos of the car", null, null,
            null, null, null, false, null, null, null, null, null, null, null, null, null);
}
