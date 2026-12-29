using System.Globalization;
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

    private const string KindRefusal = "recordKind must be ImageIntake or Unidentified.";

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

        // The record kind is a name alone: a number, a compound or another
        // spelling is refused before anything is read or written, so no value
        // can fall through to a record.
        foreach (var (rpcId, recordKind) in new[] { (30, "99"), (31, "1"), (32, "0"), (33, "ImageIntake,Unidentified"), (34, "VehicleImages") })
        {
            using (var refused = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_intake_record_get", new
            {
                recordKind,
                recordId = imageIntakeId
            })))
            {
                Assert.Contains(KindRefusal, await ReadErrorTextAsync(refused), StringComparison.Ordinal);
            }

            using (var refused = await PostMcpAsync(client, token, ToolCallPayload(rpcId + 10, "pegasus_intake_record_note_add", new
            {
                recordKind,
                recordId = imageIntakeId,
                note = "Not by a number.",
                operationKey = $"mcp:record-note-kind-{rpcId}"
            })))
            {
                Assert.Contains(KindRefusal, await ReadErrorTextAsync(refused), StringComparison.Ordinal);
            }
        }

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
            // The History is the record's lifecycle events with its registration
            // readings, as its page reads them: a registration is kept in the
            // intake mutation history, not here, and the no-plate engine leaves
            // the one reading, which a Vehicle images record offers no Dismiss on.
            Assert.Equal(1, detail.GetProperty("history").GetProperty("total").GetInt32());
            Assert.Equal(1, detail.GetProperty("history").GetProperty("page").GetInt32());
            var reading = Assert.Single(detail.GetProperty("history").GetProperty("items").EnumerateArray());
            Assert.Equal(JsonValueKind.Null, reading.GetProperty("image").ValueKind);
            Assert.Equal(JsonValueKind.Null, reading.GetProperty("unidentified").ValueKind);
            Assert.Equal("NoReadableResult", reading.GetProperty("reading").GetProperty("outcome").GetString());
            Assert.False(reading.GetProperty("reading").GetProperty("canDismiss").GetBoolean());
            Assert.Equal(JsonValueKind.Null, detail.GetProperty("mail").ValueKind);
            Assert.Equal(JsonValueKind.Null, detail.GetProperty("chat").ValueKind);
        }

        // One note, and the acknowledgement that does not move with the record.
        foreach (var (rpcId, note) in new[] { (4, "  Checked the photographs.  "), (5, "Checked the photographs.") })
        {
            using var response = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_intake_record_note_add", new
            {
                recordKind = "ImageIntake",
                recordId = imageIntakeId,
                note,
                operationKey = "mcp:record-note"
            }));
            var acknowledged = await ReadStructuredContentAsync(response);
            Assert.Equal(
                new[] { "ImageIntake", imageIntakeId.ToString("D"), "mcp:record-note" },
                new[] { acknowledged.GetProperty("recordKind").GetString()!, acknowledged.GetProperty("recordId").GetGuid().ToString("D"), acknowledged.GetProperty("operationKey").GetString()! });
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(6, "pegasus_intake_record_get", new
        {
            recordKind = "ImageIntake",
            recordId = imageIntakeId
        })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal(1, detail.GetProperty("notes").GetProperty("total").GetInt32());
            var entry = Assert.Single(detail.GetProperty("notes").GetProperty("items").EnumerateArray());
            Assert.Equal("Checked the photographs.", entry.GetProperty("note").GetString());
            Assert.Equal("Automation", entry.GetProperty("actorKind").GetString());
            Assert.Equal("pegasus-automation", entry.GetProperty("actorSubjectId").GetString());
            Assert.Equal("Automation", entry.GetProperty("actor").GetString());
            Assert.False(entry.GetProperty("viaConnector").GetBoolean());
            Assert.Equal(JsonValueKind.Null, entry.GetProperty("unidentifiedReference").ValueKind);
        }

        foreach (var (rpcId, note, key, refusal) in new[]
        {
            (7, "A different note under the same key.", "mcp:record-note", "This operation key is already associated with a different note."),
            (8, "   ", "mcp:record-note-blank", "A note is required.")
        })
        {
            using var refused = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_intake_record_note_add", new
            {
                recordKind = "ImageIntake",
                recordId = imageIntakeId,
                note,
                operationKey = key
            }));
            Assert.Contains(refusal, await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        // A note needs no lease and changes neither the record's version nor its
        // place in the queue.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(9, "pegasus_image_intake_get", new { imageIntakeId })))
        {
            Assert.Equal(version, (await ReadStructuredContentAsync(response)).GetProperty("version").GetInt64());
        }

        // A record that is not there, or a record of the other kind, is refused by name.
        foreach (var (rpcId, recordKind, recordId, refusal) in new (int RpcId, string RecordKind, Guid RecordId, string Refusal)[]
        {
            (10, "ImageIntake", Guid.NewGuid(), "The Image Intake record was not found."),
            (11, "Unidentified", imageIntakeId, "The Unidentified item was not found.")
        })
        {
            using var refused = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_intake_record_get", new
            {
                recordKind,
                recordId
            }));
            Assert.Contains(refusal, await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        using (var closed = await PostMcpAsync(client, token, ToolCallPayload(12, "pegasus_image_intake_action", new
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

        // Closure leaves the note readable, without the form.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(13, "pegasus_intake_record_get", new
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

        // A retry of the key answered before the closure is answered the same
        // after it; a new key on the closed record is refused.
        using (var retried = await PostMcpAsync(client, token, ToolCallPayload(14, "pegasus_intake_record_note_add", new
        {
            recordKind = "ImageIntake",
            recordId = imageIntakeId,
            note = "Checked the photographs.",
            operationKey = "mcp:record-note"
        })))
        {
            var acknowledged = await ReadStructuredContentAsync(retried);
            Assert.Equal(imageIntakeId, acknowledged.GetProperty("recordId").GetGuid());
            Assert.Equal("mcp:record-note", acknowledged.GetProperty("operationKey").GetString());
        }

        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(15, "pegasus_intake_record_note_add", new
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

    /// <summary>
    /// A note names its writer as the record resolves the name: a member of
    /// staff by username, the same member of staff through their connector
    /// with the connector mark, and the Automation Actor as Automation.
    /// </summary>
    [Fact]
    public async Task ANoteNamesItsWriterAsTheRecordDoes()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        using var mcpFactory = WithAutomationMcp(factory);
        using var staff = IntakeWebDriver.CreateClient(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.IntakeScope);
        var (imageIntakeId, _, _) = await RegisterRecordAsync(mcpFactory, staff, client, token, "note-writers");
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<AddIntakeRecordNote>().ExecuteAsync(
                new(
                    IntakeRecord.VehicleImages(imageIntakeId),
                    ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]),
                    "page-note",
                    "Added on the page."),
                CancellationToken.None);
        }

        using var connector = CreateConnector(mcpFactory);
        var connectorToken = await ConnectorTokenAsync(mcpFactory, connector, AutomationMcp.IntakeScope);
        // A connector's token is presented as the connector presents it.
        using (var response = await PostMcpAsync(connector, connectorToken, ToolCallPayload(1, "pegasus_intake_record_note_add", new
        {
            recordKind = "ImageIntake",
            recordId = imageIntakeId,
            note = "Added through the connector.",
            operationKey = "mcp:connector-note"
        })))
        {
            var acknowledged = await ReadStructuredContentAsync(response);
            Assert.Equal(imageIntakeId, acknowledged.GetProperty("recordId").GetGuid());
        }

        using (var added = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_intake_record_note_add", new
        {
            recordKind = "ImageIntake",
            recordId = imageIntakeId,
            note = "Added by the Actor.",
            operationKey = "mcp:actor-note"
        })))
        {
            _ = await ReadStructuredContentAsync(added);
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_intake_record_get", new
        {
            recordKind = "ImageIntake",
            recordId = imageIntakeId
        })))
        {
            var notes = (await ReadStructuredContentAsync(response)).GetProperty("notes").GetProperty("items").EnumerateArray()
                .ToDictionary(note => note.GetProperty("note").GetString()!);
            Assert.Equal(3, notes.Count);
            var page = notes["Added on the page."];
            Assert.Equal("Staff", page.GetProperty("actorKind").GetString());
            Assert.Equal(DevelopmentOfflineIdentity.UserName, page.GetProperty("actor").GetString());
            Assert.False(page.GetProperty("viaConnector").GetBoolean());
            var connectorNote = notes["Added through the connector."];
            Assert.Equal("Staff", connectorNote.GetProperty("actorKind").GetString());
            Assert.Equal(DevelopmentOfflineIdentity.UserName, connectorNote.GetProperty("actor").GetString());
            Assert.True(connectorNote.GetProperty("viaConnector").GetBoolean());
            var actor = notes["Added by the Actor."];
            Assert.Equal("Automation", actor.GetProperty("actorKind").GetString());
            Assert.Equal("Automation", actor.GetProperty("actor").GetString());
            Assert.False(actor.GetProperty("viaConnector").GetBoolean());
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
            // History lists the registration reading with the item's events,
            // and says the open item offers Dismiss on it.
            var reading = Assert.Single(
                detail.GetProperty("history").GetProperty("items").EnumerateArray(),
                entry => entry.GetProperty("reading").ValueKind == JsonValueKind.Object);
            Assert.Equal("Suggested", reading.GetProperty("reading").GetProperty("outcome").GetString());
            Assert.True(reading.GetProperty("reading").GetProperty("canDismiss").GetBoolean());
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_intake_record_note_add", new
        {
            recordKind = "Unidentified",
            recordId = itemId,
            note = "Customer says the car is at Yaxley.",
            operationKey = "mcp:item-note"
        })))
        {
            var acknowledged = await ReadStructuredContentAsync(response);
            Assert.Equal("Unidentified", acknowledged.GetProperty("recordKind").GetString());
            Assert.Equal(itemId, acknowledged.GetProperty("recordId").GetGuid());
        }

        // A number is not a kind: the item's own id under it writes nothing.
        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(10, "pegasus_intake_record_note_add", new
        {
            recordKind = "1",
            recordId = itemId,
            note = "Not by a number.",
            operationKey = "mcp:item-note-number"
        })))
        {
            Assert.Contains(KindRefusal, await ReadErrorTextAsync(refused), StringComparison.Ordinal);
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

        // Resolution leaves the item's notes and reading readable, without the
        // form and without Dismiss.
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
            var reading = Assert.Single(
                detail.GetProperty("history").GetProperty("items").EnumerateArray(),
                entry => entry.GetProperty("reading").ValueKind == JsonValueKind.Object);
            Assert.False(reading.GetProperty("reading").GetProperty("canDismiss").GetBoolean());
        }

        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(6, "pegasus_intake_record_note_add", new
        {
            recordKind = "Unidentified",
            recordId = itemId,
            note = "Too late.",
            operationKey = "mcp:item-note-resolved"
        })))
        {
            _ = await ReadErrorTextAsync(refused);
        }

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

    /// <summary>
    /// A grouped Unidentified item's file downloads with the id its get returns
    /// (#2990): the processed receipt's, not the staged one.
    /// </summary>
    [Fact]
    public async Task AGroupedItemsFileDownloadsWithTheIdItsGetReturns()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine("AB12CDE", confidence: 0.5));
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
        string reference;
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(scope.ServiceProvider);
            var item = Assert.IsType<UnidentifiedItem>(await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>()
                .GetByOriginAsync(UnidentifiedOrigin.SubmissionGroup(groupId), CancellationToken.None));
            reference = item.Reference;
        }

        Guid memberReceiptId;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_unidentified_get", new { reference })))
        {
            var sources = (await ReadStructuredContentAsync(response)).GetProperty("sources");
            Assert.Equal(2, sources.GetArrayLength());
            memberReceiptId = sources[0].GetProperty("receiptId").GetGuid();
        }

        using var download = await PostMcpAsync(client, token, ToolCallPayload(
            2, "pegasus_unidentified_source_download", new { reference, memberReceiptId }));
        Assert.Equal(memberReceiptId, (await ReadStructuredContentAsync(download)).GetProperty("receiptId").GetGuid());
    }

    /// <summary>
    /// An Unidentified group's History lists every member's registration
    /// readings in member order, as its record does.
    /// </summary>
    [Fact]
    public async Task AGroupsHistoryListsEveryMembersReadingsInMemberOrder()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine("AB12CDE", confidence: 0.5));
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
        Guid[] memberReceiptIds;
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(scope.ServiceProvider);
            var item = Assert.IsType<UnidentifiedItem>(await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>()
                .GetByOriginAsync(UnidentifiedOrigin.SubmissionGroup(groupId), CancellationToken.None));
            itemId = item.Id;
            var context = await scope.ServiceProvider.GetRequiredService<GetUnidentifiedItemContext>()
                .ExecuteAsync(ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]), item.Id, CancellationToken.None);
            memberReceiptIds = context!.MemberReceipts.Select(receipt => receipt.Id).ToArray();
        }
        Assert.Equal(2, memberReceiptIds.Length);

        using var response = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_intake_record_get", new
        {
            recordKind = "Unidentified",
            recordId = itemId
        }));
        var history = (await ReadStructuredContentAsync(response)).GetProperty("history");
        var readings = history.GetProperty("items").EnumerateArray()
            .Where(entry => entry.GetProperty("reading").ValueKind == JsonValueKind.Object)
            .Select(entry => entry.GetProperty("reading"))
            .ToArray();
        Assert.Equal(2, readings.Length);
        Assert.Equal(
            memberReceiptIds,
            readings.Select(reading => reading.GetProperty("receiptId").GetGuid()).ToArray());
        Assert.All(readings, reading => Assert.Equal("Suggested", reading.GetProperty("outcome").GetString()));
    }

    /// <summary>
    /// One upload of three photographs, two vehicles: the connector splits one
    /// off the open item, registers the rest and splits another off that
    /// record, and a repeated key answers with the record it made.
    /// </summary>
    [Fact]
    public async Task SplitImagesTakesPicturesOffAnItemAndOffARecord()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        using var mcpFactory = WithAutomationMcp(factory);
        using var staff = IntakeWebDriver.CreateClient(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.IntakeScope);
        var form = await IntakeWebDriver.GetUploadFormTokensAsync(staff);
        var upload = await IntakeWebDriver.PostUploadManyAsync(
            staff, form.AntiforgeryToken, form.ExternalReceiptToken,
            [.. Enumerable.Range(1, 3).Select(index => ($"shot-{index}.jpg", "image/jpeg", MultiFormatFixture.Photograph(index)))]);
        var groupId = Guid.Parse(upload.Location!.OriginalString.Split('/').Last());
        await IntakeWebDriver.ProcessQueuedAsync(mcpFactory, upload);
        string reference;
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(scope.ServiceProvider);
            reference = Assert.IsType<UnidentifiedItem>(await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>()
                .GetByOriginAsync(UnidentifiedOrigin.SubmissionGroup(groupId), CancellationToken.None)).Reference;
        }

        Guid[] assetIds;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_unidentified_get", new { reference })))
        {
            var images = (await ReadStructuredContentAsync(response)).GetProperty("images").EnumerateArray().ToArray();
            Assert.All(images, image => Assert.True(image.GetProperty("canSplit").GetBoolean()));
            assetIds = [.. images.Select(image => image.GetProperty("assetId").GetGuid())];
        }
        Assert.Equal(3, assetIds.Length);

        var itemSplit = new
        {
            reference, action = "split_images", assetIds = new[] { assetIds[2] }, vehicleRegistration = "xy34 zzz",
            reason = "Another car.", operationKey = "mcp:split-item"
        };
        Guid firstSplit = default;
        foreach (var (rpcId, isReplay) in new[] { (2, false), (3, true) })
        {
            using var response = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_unidentified_action", itemSplit));
            var result = await ReadStructuredContentAsync(response);
            Assert.Equal(isReplay, result.GetProperty("isReplay").GetBoolean());
            Assert.Equal("XY34ZZZ-01", result.GetProperty("imageIntakeReference").GetString());
            var made = result.GetProperty("imageIntakeId").GetGuid();
            Assert.True(!isReplay || made == firstSplit);
            firstSplit = made;
        }

        Guid imageIntakeId;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_unidentified_action", new
        {
            reference, action = "register_images", vehicleRegistration = "ab12 cde", reason = "Read from the image.",
            operationKey = "mcp:register-rest"
        })))
        {
            imageIntakeId = (await ReadStructuredContentAsync(response)).GetProperty("imageIntakeId").GetGuid();
        }
        await ImageIntakeTestData.ProcessImageCaseCustodyAsync(factory);

        long version;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_image_intake_get", new { imageIntakeId })))
        {
            var detail = await ReadStructuredContentAsync(response);
            version = detail.GetProperty("version").GetInt64();
            // The picture the record was registered from stays with it.
            Assert.Equal(
                [(assetIds[0], false), (assetIds[1], true)],
                detail.GetProperty("images").EnumerateArray()
                    .Select(image => (image.GetProperty("assetId").GetGuid(), image.GetProperty("canSplit").GetBoolean())).ToArray());
        }

        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(6, "pegasus_image_intake_action", new
        {
            imageIntakeId, action = "close", expectedVersion = version, reason = "Done.", assetIds = new[] { assetIds[1] },
            operationKey = "mcp:split-stray"
        })))
        {
            Assert.Contains("Only split_images takes assetIds.", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        var recordSplit = new
        {
            imageIntakeId, action = "split_images", expectedVersion = version, assetIds = new[] { assetIds[1] },
            vehicleRegistration = "xy34 zzz", reason = "Another car.", operationKey = "mcp:split-record"
        };
        foreach (var rpcId in new[] { 7, 8 })
        {
            using var response = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_image_intake_action", recordSplit));
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal(version + 1, detail.GetProperty("version").GetInt64());
            Assert.Equal("XY34ZZZ-02", detail.GetProperty("splitImageIntakeReference").GetString());
            Assert.Equal(assetIds[0], Assert.Single(detail.GetProperty("images").EnumerateArray()).GetProperty("assetId").GetGuid());
            Assert.Equal("Images split to XY34ZZZ-02. Another car.",
                Assert.Single(detail.GetProperty("history").EnumerateArray()).GetProperty("reason").GetString());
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
                "action must be set_principal, close, correct_registration or split_images."),
            (4, new { imageIntakeId, action = "set_principal", expectedVersion = version,
                vehicleRegistration = "ab12 cde", operationKey = "mcp:correct-stray" },
                "set_principal takes principalId and no reason or vehicleRegistration.")
        })
        {
            using var refused = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_image_intake_action", arguments));
            Assert.Contains(refusal, await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        // The record moves on by another change, so a correction at the version first
        // read is refused.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_image_intake_action", new
        {
            imageIntakeId,
            action = "set_principal",
            expectedVersion = version,
            principalId,
            operationKey = "mcp:correct-principal"
        })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal(version + 1, detail.GetProperty("version").GetInt64());
            Assert.False(detail.GetProperty("isReplay").GetBoolean());
        }

        // The same key repeating the Principal answers the record as it stands;
        // clearing the Principal under that key is another request.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(16, "pegasus_image_intake_action", new
        {
            imageIntakeId,
            action = "set_principal",
            expectedVersion = version,
            principalId,
            operationKey = "mcp:correct-principal"
        })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.True(detail.GetProperty("isReplay").GetBoolean());
            Assert.Equal(version + 1, detail.GetProperty("version").GetInt64());
        }
        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(17, "pegasus_image_intake_action", new
        {
            imageIntakeId,
            action = "set_principal",
            expectedVersion = version,
            operationKey = "mcp:correct-principal"
        })))
        {
            Assert.Contains("with different inputs", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(6, "pegasus_image_intake_action", new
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

        // An explicit lease from pegasus_edit_begin carries the correction.
        string leaseToken;
        using (var begun = await PostMcpAsync(client, token, ToolCallPayload(7, "pegasus_edit_begin", new
        {
            recordKind = "ImageIntake",
            recordId = imageIntakeId,
            expectedVersion = version + 1,
            operationKey = "mcp:correct-lease"
        })))
        {
            leaseToken = (await ReadStructuredContentAsync(begun)).GetProperty("editLeaseToken").GetString()!;
        }

        long correctedVersion;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(8, "pegasus_image_intake_action", new
        {
            imageIntakeId,
            action = "correct_registration",
            expectedVersion = version + 1,
            vehicleRegistration = "ab12 cde",
            editLeaseToken = leaseToken,
            operationKey = "mcp:correct-registration"
        })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal("AB12CDE", detail.GetProperty("registration").GetString());
            Assert.Equal("EF56GHI-01", detail.GetProperty("reference").GetString());
            correctedVersion = detail.GetProperty("version").GetInt64();
            Assert.Equal(version + 2, correctedVersion);
            var correction = Assert.Single(
                detail.GetProperty("history").EnumerateArray(),
                entry => entry.GetProperty("eventType").GetString() == "image_intake_registration_corrected");
            Assert.Equal("Registration corrected from EF56GHI to AB12CDE.", correction.GetProperty("reason").GetString());
            Assert.Equal(version + 1, correction.GetProperty("beforeVersion").GetInt64());
            Assert.Equal(correctedVersion, correction.GetProperty("afterVersion").GetInt64());
        }

        // The record's own timeline shows the same event, with its actor named.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(9, "pegasus_intake_record_get", new
        {
            recordKind = "ImageIntake",
            recordId = imageIntakeId
        })))
        {
            var detail = await ReadStructuredContentAsync(response);
            var correction = Assert.Single(
                detail.GetProperty("history").GetProperty("items").EnumerateArray(),
                entry => entry.GetProperty("image").ValueKind == JsonValueKind.Object
                    && entry.GetProperty("image").GetProperty("eventType").GetString() == "image_intake_registration_corrected");
            Assert.Equal("Automation", correction.GetProperty("image").GetProperty("actor").GetString());
        }

        // An exact retry at the version first read answers the record as it stands,
        // and the same key with another registration is refused, the lease still held
        // or not.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(10, "pegasus_image_intake_action", new
        {
            imageIntakeId,
            action = "correct_registration",
            expectedVersion = version + 1,
            vehicleRegistration = "ab12 cde",
            editLeaseToken = leaseToken,
            operationKey = "mcp:correct-registration"
        })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.True(detail.GetProperty("isReplay").GetBoolean());
            Assert.Equal("AB12CDE", detail.GetProperty("registration").GetString());
            Assert.Equal(correctedVersion, detail.GetProperty("version").GetInt64());
        }

        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(11, "pegasus_image_intake_action", new
        {
            imageIntakeId,
            action = "correct_registration",
            expectedVersion = correctedVersion,
            vehicleRegistration = "cd34 efg",
            editLeaseToken = leaseToken,
            operationKey = "mcp:correct-registration"
        })))
        {
            Assert.Contains("with different inputs", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(18, "pegasus_image_intake_action", new
        {
            imageIntakeId,
            action = "correct_registration",
            expectedVersion = correctedVersion,
            vehicleRegistration = "cd34 efg",
            editLeaseToken = leaseToken,
            operationKey = "mcp:correct-registration-again"
        })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal("CD34EFG", detail.GetProperty("registration").GetString());
            Assert.Equal(correctedVersion + 1, detail.GetProperty("version").GetInt64());
        }

        using (var ended = await PostMcpAsync(client, token, ToolCallPayload(12, "pegasus_edit_end", new
        {
            recordKind = "ImageIntake",
            recordId = imageIntakeId,
            editLeaseToken = leaseToken,
            operationKey = "mcp:correct-lease-end"
        })))
        {
            _ = await ReadStructuredContentAsync(ended);
        }

        // With no token the change holds the record's edit scope for its one
        // command; the same registration again leaves the version alone.
        var currentVersion = correctedVersion + 1;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(13, "pegasus_image_intake_action", new
        {
            imageIntakeId,
            action = "correct_registration",
            expectedVersion = currentVersion,
            vehicleRegistration = "CD34 EFG",
            operationKey = "mcp:correct-same"
        })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal(currentVersion, detail.GetProperty("version").GetInt64());
            Assert.Equal("CD34EFG", detail.GetProperty("registration").GetString());
        }

        // A correction that changed nothing keeps its key too.
        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(19, "pegasus_image_intake_action", new
        {
            imageIntakeId,
            action = "correct_registration",
            expectedVersion = currentVersion,
            vehicleRegistration = "EF56 GHI",
            operationKey = "mcp:correct-same"
        })))
        {
            Assert.Contains("with different inputs", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        using (var closed = await PostMcpAsync(client, token, ToolCallPayload(14, "pegasus_image_intake_action", new
        {
            imageIntakeId,
            action = "close",
            expectedVersion = currentVersion,
            reason = "The images belong to no instruction.",
            operationKey = "mcp:correct-close"
        })))
        {
            Assert.False((await ReadStructuredContentAsync(closed)).GetProperty("isReplay").GetBoolean());
        }

        // The repeated close answers the closed record; another reason or version is another request.
        using (var repeated = await PostMcpAsync(client, token, ToolCallPayload(20, "pegasus_image_intake_action", new
        {
            imageIntakeId,
            action = "close",
            expectedVersion = currentVersion,
            reason = "The images belong to no instruction.",
            operationKey = "mcp:correct-close"
        })))
        {
            var detail = await ReadStructuredContentAsync(repeated);
            Assert.True(detail.GetProperty("isReplay").GetBoolean());
            Assert.Equal(currentVersion + 1, detail.GetProperty("version").GetInt64());
        }
        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(21, "pegasus_image_intake_action", new
        {
            imageIntakeId,
            action = "close",
            expectedVersion = currentVersion,
            reason = "Another reason.",
            operationKey = "mcp:correct-close"
        })))
        {
            Assert.Contains("with different inputs", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }
        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(22, "pegasus_image_intake_action", new
        {
            imageIntakeId,
            action = "close",
            expectedVersion = currentVersion + 1,
            reason = "The images belong to no instruction.",
            operationKey = "mcp:correct-close"
        })))
        {
            Assert.Contains("with different inputs", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(15, "pegasus_image_intake_action", new
        {
            imageIntakeId,
            action = "correct_registration",
            expectedVersion = currentVersion + 1,
            vehicleRegistration = "ef56 ghi",
            operationKey = "mcp:correct-closed"
        })))
        {
            Assert.Contains(
                "A terminal Image-initiated Case cannot be changed.",
                await ReadErrorTextAsync(refused),
                StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Pairing runs again on the corrected registration: a manual upload
    /// pairs by itself with a Case created after it registered
    /// ([image intake], image-intake.md), so once the plate is corrected the
    /// record joins the Case that carries it.
    /// </summary>
    [Fact]
    public async Task ACorrectedRegistrationPairsTheRecordWithTheCaseItNowMatches()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        using var mcpFactory = WithAutomationMcp(factory);
        using var staff = IntakeWebDriver.CreateClient(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.IntakeScope);
        var (imageIntakeId, version, _) = await RegisterRecordAsync(mcpFactory, staff, client, token, "correction-pairing");
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(mcpFactory, staff, "AB12 CDE", "MCP-CORRECT-PAIR");
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var context = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            // The host's clock stands still, so the Case is dated after the registration by hand.
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE Cases SET CreatedAtUtc = {At.AddMinutes(1)} WHERE Id = {caseId}");
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_image_intake_get", new { imageIntakeId })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal("EF56GHI", detail.GetProperty("registration").GetString());
            Assert.Equal(JsonValueKind.Null, detail.GetProperty("associatedCaseId").ValueKind);
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_image_intake_action", new
        {
            imageIntakeId,
            action = "correct_registration",
            expectedVersion = version,
            vehicleRegistration = "ab12 cde",
            operationKey = "mcp:correct-to-pair"
        })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal("AB12CDE", detail.GetProperty("registration").GetString());
            Assert.Equal("MergedIntoInstructionCase", detail.GetProperty("state").GetString());
            Assert.Equal(caseId, detail.GetProperty("associatedCaseId").GetGuid());
        }

        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            var record = (await scope.ServiceProvider.GetRequiredService<IImageIntakeQueries>()
                .GetAsync(imageIntakeId, CancellationToken.None))!;
            Assert.Equal(caseId, record.AssociatedCaseId);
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
    /// A conversation longer than the tab's page continues from the cursor the
    /// answer names, without a gap or a repeat, when every message shares one
    /// time.
    /// </summary>
    [Fact]
    public async Task ALongTiedConversationContinuesFromItsCursorWithoutAGapOrARepeat()
    {
        using var baseFactory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        using var mcpFactory = WithAutomationMcp(baseFactory).WithWebHostBuilder(builder =>
            builder.UseSetting("WhatsApp:Readers:office1:Token", "test-record-chat-long-mcp-token"));
        using var staff = IntakeWebDriver.CreateClient(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.IntakeScope);
        var (imageIntakeId, _, receiptId) = await RegisterRecordAsync(mcpFactory, staff, client, token, "record-chat-long");
        await MakeTheRecordAChatMemberAsync(mcpFactory, imageIntakeId, receiptId, count: 53);

        var withChat = await RequestTokenAsync(client, AutomationMcp.IntakeScope + " " + AutomationMcp.WhatsAppScope);

        // The tab's page, then the three it leaves for the cursor it names: two
        // calls, so a cursor that repeats its page fails here rather than looping.
        string[] firstPage;
        DateTimeOffset beforeUtc;
        Guid beforeId;
        using (var response = await PostMcpAsync(client, withChat, ToolCallPayload(10, "pegasus_intake_record_get", new
        {
            recordKind = "ImageIntake",
            recordId = imageIntakeId
        })))
        {
            var chat = (await ReadStructuredContentAsync(response)).GetProperty("chat");
            firstPage = chat.GetProperty("messages").EnumerateArray()
                .Select(message => message.GetProperty("providerMessageId").GetString()!)
                .ToArray();
            Assert.Equal(50, firstPage.Length);
            beforeUtc = chat.GetProperty("next").GetProperty("beforeUtc").GetDateTimeOffset();
            beforeId = chat.GetProperty("next").GetProperty("beforeId").GetGuid();
        }

        string[] secondPage;
        using (var response = await PostMcpAsync(client, withChat, ToolCallPayload(11, "pegasus_intake_record_get", new
        {
            recordKind = "ImageIntake",
            recordId = imageIntakeId,
            beforeUtc,
            beforeId
        })))
        {
            var chat = (await ReadStructuredContentAsync(response)).GetProperty("chat");
            secondPage = chat.GetProperty("messages").EnumerateArray()
                .Select(message => message.GetProperty("providerMessageId").GetString()!)
                .ToArray();
            Assert.Equal(3, secondPage.Length);
            Assert.Equal(JsonValueKind.Null, chat.GetProperty("next").ValueKind);
        }

        string[] seen = [.. firstPage, .. secondPage];
        Assert.Equal(53, seen.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(
            Enumerable.Range(1, 53)
                .Select(index => "m-tie-" + index.ToString("D3", CultureInfo.InvariantCulture))
                .Order(StringComparer.Ordinal)
                .ToArray(),
            seen.Order(StringComparer.Ordinal).ToArray());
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
    /// confirmed to the QDOS Principal's organisation. With <paramref name="count"/>
    /// the burst carries that many messages at one time instead of one.
    /// </summary>
    private static async Task MakeTheRecordAChatMemberAsync(
        WebApplicationFactory<Program> factory,
        Guid imageIntakeId,
        Guid receiptId,
        int count = 1)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        WhatsAppMessageInput[] messages = count == 1
            ? [Message("m-record", "Sam")]
            : Enumerable.Range(1, count)
                .Select(index => Message("m-tie-" + index.ToString("D3", CultureInfo.InvariantCulture), "Sam"))
                .ToArray();
        await services.GetRequiredService<IWhatsAppStore>().ApplyBatchAsync("default",
            new(
                Guid.NewGuid(), false, At,
                new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 1, 0, 0, 0, null, false, At, 1),
                null,
                [new WhatsAppChatInput(ChatJid, "Oakwood Repairs", false, null, null, null, null, null, false, At, 0, 0, null, false, false)],
                null,
                messages,
                null, null, null),
            WhatsAppOwnNumbers.None,
            At,
            CancellationToken.None);
        var dbFactory = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using (var context = await dbFactory.CreateDbContextAsync())
        {
            var firstProviderId = count == 1 ? "m-record" : "m-tie-001";
            var firstId = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(message => message.ProviderMessageId == firstProviderId)
                .Select(message => message.Id)
                .SingleAsync(CancellationToken.None);
            var memberToken = WhatsAppBurstIntake.GroupToken(firstId);
            await context.Database.ExecuteSqlAsync(
                $"UPDATE RetainedWhatsAppMessages SET MediaBurstKey = {memberToken} WHERE ChatId = (SELECT ChatId FROM RetainedWhatsAppMessages WHERE Id = {firstId})");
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
