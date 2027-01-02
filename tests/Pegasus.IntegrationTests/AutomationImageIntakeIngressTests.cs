using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Mcp;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Caller evidence for the staff image acts the Automation Actor takes:
/// Register images and a reading's Dismiss on an Unidentified item and on a
/// received item, the Vehicle images record's Principal and Close with reason,
/// and the one decision on an upload of several files, each through the gated
/// /mcp host and the same commands as the staff pages
/// (<see cref="ImageIntakeWebTests"/>, <see cref="UploadConfirmationWebTests"/>).
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class AutomationImageIntakeIngressTests
{
    [Fact]
    public async Task TheActorDismissesAReadingRegistersImagesAndClosesTheVehicleImagesRecord()
    {
        // A read below the automatic bar: the image goes to Unidentified with a
        // suggested reading, which is the reading Dismiss is offered on.
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine("AB12CDE", confidence: 0.5));
        using var mcpFactory = WithAutomationMcp(factory);
        using var staff = IntakeWebDriver.CreateClient(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var upload = await IntakeWebDriver.UploadAndProcessAsync(
            mcpFactory,
            staff,
            "vehicle.png",
            "image/png",
            Convert.FromBase64String(MultiFormatFixture.TinyPngBase64),
            Guid.NewGuid().ToString("N"));
        var reference = await UnidentifiedReferenceAsync(mcpFactory, IntakeWebDriver.ReceiptId(upload));
        var unreadReadingId = await RecordUnreadReadingAsync(mcpFactory, IntakeWebDriver.ReceiptId(upload));
        var principalId = await ImageIntakeTestData.SeedPrincipalAsync(mcpFactory.Services, "IMGMCP");

        var casesOnly = await RequestTokenAsync(client, "automation.cases");
        using (var denied = await PostMcpAsync(client, casesOnly, ToolCallPayload(1, "pegasus_unidentified_action", new
        {
            reference,
            action = "dismiss_reading",
            reason = "No plate is visible.",
            readingId = Guid.NewGuid(),
            operationKey = "mcp:dismiss-scope"
        })))
        {
            await AssertScopeDeniedAsync(denied, AutomationMcp.IntakeScope);
        }

        var token = await RequestTokenAsync(client, "automation.intake");
        Guid readingId;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_unidentified_get", new { reference })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.True(detail.GetProperty("canRegisterImages").GetBoolean());
            var readings = detail.GetProperty("readings").EnumerateArray().ToArray();
            var reading = Assert.Single(readings, candidate => candidate.GetProperty("outcome").GetString() == "Suggested");
            Assert.Equal("Pending", reading.GetProperty("disposition").GetString());
            Assert.True(reading.GetProperty("canDismiss").GetBoolean());
            readingId = reading.GetProperty("id").GetGuid();
            var unread = Assert.Single(readings, candidate => candidate.GetProperty("id").GetGuid() == unreadReadingId);
            Assert.Equal("Pending", unread.GetProperty("disposition").GetString());
            Assert.False(unread.GetProperty("canDismiss").GetBoolean());
        }

        // A pending reading Dismiss is not offered on is refused, and stays pending.
        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(30, "pegasus_unidentified_action", new
        {
            reference,
            action = "dismiss_reading",
            reason = "No plate is visible.",
            readingId = unreadReadingId,
            operationKey = "mcp:dismiss-unread"
        })))
        {
            Assert.Contains(
                "dismiss_reading is not offered on this reading; pegasus_unidentified_get lists the readings that offer it.",
                await ReadErrorTextAsync(refused),
                StringComparison.Ordinal);
        }
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            var stored = await scope.ServiceProvider.GetRequiredService<IVrmSuggestionStore>()
                .ListForReceiptAsync(IntakeWebDriver.ReceiptId(upload), CancellationToken.None);
            Assert.Equal(
                ImageVrmSuggestionDisposition.Pending,
                Assert.Single(stored, candidate => candidate.Id == unreadReadingId).Disposition);
        }

        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_unidentified_action", new
        {
            reference,
            action = "dismiss_reading",
            reason = "No plate is visible.",
            readingId = Guid.NewGuid(),
            operationKey = "mcp:dismiss-other"
        })))
        {
            Assert.Contains("The reading is not on this item.", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_unidentified_action", new
        {
            reference,
            action = "dismiss_reading",
            reason = "No plate is visible.",
            readingId,
            operationKey = "mcp:dismiss-reading"
        })))
        {
            var dismissed = await ReadStructuredContentAsync(response);
            Assert.Equal("Dismissed", dismissed.GetProperty("reading").GetProperty("disposition").GetString());
            Assert.False(dismissed.GetProperty("isReplay").GetBoolean());
        }

        // The same dismissal again answers from the reading, which no longer offers Dismiss;
        // the key with another reason is refused.
        foreach (var (rpcId, reason) in new[] { (40, "No plate is visible."), (41, "The plate is unreadable.") })
        {
            using var response = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_unidentified_action", new
            {
                reference,
                action = "dismiss_reading",
                reason,
                readingId,
                operationKey = "mcp:dismiss-reading"
            }));
            if (rpcId == 40)
            {
                var repeat = await ReadStructuredContentAsync(response);
                Assert.True(repeat.GetProperty("isReplay").GetBoolean());
                Assert.Equal("Dismissed", repeat.GetProperty("reading").GetProperty("disposition").GetString());
            }
            else
            {
                Assert.Contains("already used for a different Unidentified request", await ReadErrorTextAsync(response), StringComparison.Ordinal);
            }
        }

        // Register images needs the registration, as the record's dialog does.
        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_unidentified_action", new
        {
            reference,
            action = "register_images",
            reason = "The Actor read the registration from the image.",
            operationKey = "mcp:register-no-registration"
        })))
        {
            Assert.Contains("A normalized vehicle registration is required.", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        var imageIntakeId = Guid.Empty;
        foreach (var (rpcId, isReplay) in new[] { (6, false), (7, true) })
        {
            using var response = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_unidentified_action", new
            {
                reference,
                action = "register_images",
                reason = "The Actor read the registration from the image.",
                vehicleRegistration = "ab12 cde",
                operationKey = "mcp:register-images"
            }));
            var registered = await ReadStructuredContentAsync(response);
            Assert.Equal(isReplay, registered.GetProperty("isReplay").GetBoolean());
            Assert.Equal("AB12CDE-01", registered.GetProperty("imageIntakeReference").GetString());
            Assert.Equal("Resolved", registered.GetProperty("item").GetProperty("state").GetString());
            imageIntakeId = registered.GetProperty("imageIntakeId").GetGuid();
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(8, "pegasus_image_intake_list", new { })))
        {
            var list = await ReadStructuredContentAsync(response);
            Assert.Contains(
                list.GetProperty("items").EnumerateArray(),
                item => item.GetProperty("id").GetGuid() == imageIntakeId);
        }

        long version;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(9, "pegasus_image_intake_get", new { imageIntakeId })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal("AB12CDE-01", detail.GetProperty("reference").GetString());
            Assert.Equal("AwaitingInstruction", detail.GetProperty("state").GetString());
            Assert.Contains(
                detail.GetProperty("principalOptions").EnumerateArray(),
                option => option.GetProperty("principalId").GetGuid() == principalId);
            version = detail.GetProperty("version").GetInt64();
        }

        // With no lease token the change holds the record's edit scope for its one command.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(10, "pegasus_image_intake_action", new
        {
            imageIntakeId,
            action = "set_principal",
            expectedVersion = version,
            principalId,
            operationKey = "mcp:image-principal"
        })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal(principalId, detail.GetProperty("principalId").GetGuid());
            Assert.True(detail.GetProperty("version").GetInt64() > version);
        }

        // The record moved on, so a close at the version first read is refused.
        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(11, "pegasus_image_intake_action", new
        {
            imageIntakeId,
            action = "close",
            expectedVersion = version,
            reason = "The images belong to no instruction.",
            operationKey = "mcp:image-close-stale"
        })))
        {
            Assert.Contains("not expected version", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        string leaseToken;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(12, "pegasus_image_intake_get", new { imageIntakeId })))
        {
            version = (await ReadStructuredContentAsync(response)).GetProperty("version").GetInt64();
        }
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(13, "pegasus_edit_begin", new
        {
            recordKind = "ImageIntake",
            recordId = imageIntakeId,
            expectedVersion = version,
            operationKey = "mcp:image-lease"
        })))
        {
            var lease = await ReadStructuredContentAsync(response);
            Assert.Equal("AB12CDE-01", lease.GetProperty("reference").GetString());
            leaseToken = lease.GetProperty("editLeaseToken").GetString()!;
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(14, "pegasus_image_intake_action", new
        {
            imageIntakeId,
            action = "close",
            expectedVersion = version,
            reason = "The images belong to no instruction.",
            editLeaseToken = leaseToken,
            operationKey = "mcp:image-close"
        })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal("StaffClosed", detail.GetProperty("state").GetString());
            Assert.Equal("The images belong to no instruction.", detail.GetProperty("closureReason").GetString());
        }

        using (var renewal = await PostMcpAsync(client, token, ToolCallPayload(15, "pegasus_edit_renew", new
        {
            recordKind = "ImageIntake",
            recordId = imageIntakeId,
            editLeaseToken = leaseToken,
            operationKey = "mcp:image-renew-after-close"
        })))
        {
            _ = await ReadErrorTextAsync(renewal);
        }
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(16, "pegasus_edit_end", new
        {
            recordKind = "ImageIntake",
            recordId = imageIntakeId,
            editLeaseToken = leaseToken,
            operationKey = "mcp:image-lease-end"
        })))
        {
            Assert.Equal("ImageIntake", (await ReadStructuredContentAsync(response)).GetProperty("recordKind").GetString());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOutcomeEndsStaffAndAutomationWritesToVehicleImages(bool merged)
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        using var host = WithAutomationMcp(factory);
        using var staff = IntakeWebDriver.CreateClient(host);
        using var client = host.CreateClient();
        var token = await RequestTokenAsync(client, "automation.intake");
        var (imageIntakeId, version) = await RegisterRecordAsync(host, client, token, "outcome");
        var address = $"/VehicleImages/{imageIntakeId:D}";
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var queries = services.GetRequiredService<IImageIntakeQueries>();
        var none = CancellationToken.None;
        var record = (await queries.GetAsync(imageIntakeId, none))!;
        var receipt = (await services.GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(record.Record.Origin.ReceiptId, none))!;
        var assetId = IntakeFileIdentity.SourceAsset(receipt)!.Id;
        var actor = ActionActor.Staff(Pegasus.Web.Authentication.DevelopmentOfflineIdentity.AdministratorId,
            [StaffRole.Administrator]);
        await services.GetRequiredService<AddIntakeRecordNote>().ExecuteAsync(
            new(IntakeRecord.VehicleImages(imageIntakeId), actor, "early", "Before the outcome."), none);
        // A malformed token after closure and a real staff token left open
        // across a system merge must both give the ordinary refusal.
        var staleToken = Guid.NewGuid().ToString("N");
        if (merged)
        {
            staleToken = (await services.GetRequiredService<IEditScopeLeases>().ClaimAsync(
                new(EditScopeKind.ImageIntake, imageIntakeId, version, actor, "edit-before-merge"), none)).Token;
            var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(host, staff, "XY34 ZZZ", "MCP-OUTCOME");
            var lease = await ImageIntakePersistenceTests.ClaimLeaseAsync(services, caseId, actor, "outcome-lease");
            await services.GetRequiredService<ILinkIntake>().ExecuteAsync(new(
                receipt.Id, caseId, receipt.Version, lease.Version, lease.Token, actor,
                "outcome-link", "Staff confirmed the destination."), none);
        }
        else
        {
            using var closed = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_image_intake_action", new
            {
                imageIntakeId, action = "close", expectedVersion = version, reason = "No instruction.",
                operationKey = "mcp:outcome-close"
            }));
            Assert.Equal("StaffClosed", (await ReadStructuredContentAsync(closed)).GetProperty("state").GetString());
        }

        var final = (await queries.GetAsync(imageIntakeId, none))!;
        Assert.Equal(merged ? ImageInitiatedCaseState.MergedIntoInstructionCase : ImageInitiatedCaseState.StaffClosed, final.State);
        var expectedVersion = final.LifecycleVersion;
        var principalId = (await SeededPrincipals.QdosAsync(services)).Id;
        var read = await IntakeWebDriver.GetHtmlAsync(staff, address);
        Assert.Contains("Before the outcome.", read, StringComparison.Ordinal);
        Assert.DoesNotContain("data-record-note-form", read, StringComparison.Ordinal);
        Assert.DoesNotContain("data-record-edit-form", read, StringComparison.Ordinal);
        var antiforgery = await IntakeWebDriver.GetAntiforgeryTokenAsync(staff);
        foreach (var (handler, status) in OutcomeWrites)
        {
            using var post = new HttpRequestMessage(HttpMethod.Post, $"{address}?handler={handler}")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["__RequestVerificationToken"] = antiforgery,
                    ["operationKey"] = Guid.NewGuid().ToString("N"),
                    ["principalId"] = principalId.ToString("D"),
                    ["editLeaseToken"] = staleToken,
                    ["expectedVersion"] = expectedVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["registration"] = "AB12CDE",
                    ["reason"] = "Not ours.",
                    ["note"] = "Too late.",
                    ["requestId"] = Guid.NewGuid().ToString("D"),
                    ["answer"] = "accept"
                })
            };
            post.Headers.Add("X-Requested-With", "fetch");
            using var refused = await staff.SendAsync(post);
            Assert.Equal((handler, status), (handler, refused.StatusCode));
            var response = await refused.Content.ReadAsStringAsync();
            if (handler == "RequestEdit")
            {
                Assert.Contains("refused", response, StringComparison.Ordinal);
            }
            Assert.DoesNotContain("data-image-registration-form", response, StringComparison.Ordinal);
            Assert.DoesNotContain("data-record-note-form", response, StringComparison.Ordinal);
        }
        await PreCaseImagePreparationWebTests.AssertReadOnlyAsync(factory, staff, address, assetId);
        using var change = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_image_intake_action", new
        {
            imageIntakeId, action = "set_principal", expectedVersion, principalId, operationKey = "mcp:late-principal"
        }));
        _ = await ReadErrorTextAsync(change);
        using var close = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_image_intake_action", new
        {
            imageIntakeId, action = "close", expectedVersion, reason = "Too late.", operationKey = "mcp:late-close"
        }));
        _ = await ReadErrorTextAsync(close);
        using var enter = await PostMcpAsync(client, token, ToolCallPayload(6, "pegasus_edit_begin", new
        {
            recordKind = "ImageIntake", recordId = imageIntakeId, expectedVersion, operationKey = "mcp:late-edit"
        }));
        _ = await ReadErrorTextAsync(enter);
        var after = (await queries.GetAsync(imageIntakeId, none))!;
        Assert.Equal(final.LifecycleVersion, after.LifecycleVersion);
        Assert.Equal(final.Record.PrincipalId, after.Record.PrincipalId);
        Assert.Equal(final.Record.NormalizedVehicleRegistration, after.Record.NormalizedVehicleRegistration);
        var notes = await services.GetRequiredService<IIntakeRecordTimelineStore>()
            .ListNotesAsync(IntakeRecord.VehicleImages(imageIntakeId), 1, none);
        Assert.Equal("Before the outcome.", Assert.Single(notes.Items).Reason);
    }

    // Refused writes redraw the read-only page. The remaining handlers
    // finish the stale edit session or report that no scope can be taken.
    private static readonly (string Handler, HttpStatusCode Status)[] OutcomeWrites =
    [
        ("Edit", HttpStatusCode.OK),
        ("Principal", HttpStatusCode.OK),
        ("CorrectRegistration", HttpStatusCode.OK),
        ("Close", HttpStatusCode.OK),
        ("AddNote", HttpStatusCode.OK),
        ("RequestEdit", HttpStatusCode.OK),
        ("AnswerEditRequest", HttpStatusCode.Conflict),
        ("WatchEditRequest", HttpStatusCode.OK),
        ("HeartbeatEdit", HttpStatusCode.Conflict),
        ("CancelEdit", HttpStatusCode.Redirect),
        ("ReleaseScopeBeacon", HttpStatusCode.NoContent)
    ];

    [Fact]
    public async Task TheActorRegistersAReceivedItemsImagesAsItsMessageDoes()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var mcpFactory = WithAutomationMcp(factory);
        using var staff = IntakeWebDriver.CreateClient(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var upload = await IntakeWebDriver.UploadAndProcessAsync(
            mcpFactory,
            staff,
            "vehicle.png",
            "image/png",
            Convert.FromBase64String(MultiFormatFixture.TinyPngBase64),
            Guid.NewGuid().ToString("N"));
        var receiptId = IntakeWebDriver.ReceiptId(upload);
        var token = await RequestTokenAsync(client, "automation.intake");

        long version;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_intake_get", new { receiptId })))
        {
            version = (await ReadStructuredContentAsync(response)).GetProperty("version").GetInt64();
        }

        foreach (var (rpcId, arguments, refusal) in new (int, object, string)[]
        {
            (2, new { receiptId, action = "register_images", expectedReceiptVersion = version,
                vehicleRegistration = "CD34EFG", reason = "Read from the image.", claimantName = "Not here",
                operationKey = "mcp:register-field" },
                "register_images takes only vehicleRegistration and reason."),
            (3, new { receiptId, action = "register_images", expectedReceiptVersion = version + 1,
                vehicleRegistration = "CD34EFG", reason = "Read from the image.",
                operationKey = "mcp:register-stale" },
                "changed since it was read")
        })
        {
            using var refused = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_intake_action", arguments));
            Assert.Contains(refusal, await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        var imageIntakeId = Guid.Empty;
        foreach (var (rpcId, isReplay) in new[] { (4, false), (5, true) })
        {
            using var response = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_intake_action", new
            {
                receiptId,
                action = "register_images",
                expectedReceiptVersion = version,
                vehicleRegistration = "cd34 efg",
                reason = "Read from the image.",
                operationKey = "mcp:register-received"
            }));
            var registered = await ReadStructuredContentAsync(response);
            Assert.Equal("register_images", registered.GetProperty("action").GetString());
            Assert.Equal(isReplay, registered.GetProperty("isReplay").GetBoolean());
            Assert.Equal("CD34EFG-01", registered.GetProperty("imageIntakeReference").GetString());
            var id = registered.GetProperty("imageIntakeId").GetGuid();
            Assert.True(imageIntakeId == Guid.Empty || imageIntakeId == id);
            imageIntakeId = id;
        }

        await using var scope = mcpFactory.Services.CreateAsyncScope();
        var receipt = await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(receiptId, CancellationToken.None);
        Assert.Equal(IntakeDecision.ImageIntakeRegistered, receipt!.Decision);
    }

    /// <summary>
    /// A Vehicle images record a member of staff holds is asked for, not taken: the Actor's
    /// <c>pegasus_edit_begin</c> with <c>takeOver</c> waits inside the call, and the holder's
    /// Accept hands it the scope, which the old holder's token no longer carries.
    /// </summary>
    [Fact]
    public async Task TheActorAsksTheStaffHolderOfAnImageRecordAndGetsTheScopeWhenTheyAccept()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var mcpFactory = WithAutomationMcp(factory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, "automation.intake");
        var (imageIntakeId, version) = await RegisterRecordAsync(mcpFactory, client, token, "ask-accept");
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
        var held = await ClaimAsStaffAsync(mcpFactory, imageIntakeId, version, staff);

        var call = PostMcpAsync(client, token, AskPayload(20, imageIntakeId, version, "mcp:image-ask-accept"));
        var request = await RecordEditTestDriver.WaitForPendingRequestAsync(
            mcpFactory, EditScopeKind.ImageIntake, imageIntakeId, staff, call);
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IEditScopeRequests>().AnswerRequestAsync(
                new(EditScopeKind.ImageIntake, imageIntakeId, staff, request.Id,
                    CaseEditRequestAnswer.Accepted, held.Token),
                CancellationToken.None);
        }

        using var response = await call;
        var lease = await ReadStructuredContentAsync(response);
        Assert.Equal("ImageIntake", lease.GetProperty("recordKind").GetString());
        Assert.False(string.IsNullOrEmpty(lease.GetProperty("editLeaseToken").GetString()));
        Assert.NotEqual(held.Token, lease.GetProperty("editLeaseToken").GetString());
        await using var after = mcpFactory.Services.CreateAsyncScope();
        await Assert.ThrowsAsync<EditScopeConflictException>(() => after.ServiceProvider
            .GetRequiredService<IEditScopeLeases>().HeartbeatAsync(
                new(EditScopeKind.ImageIntake, imageIntakeId, staff, held.Token),
                CancellationToken.None));
    }

    /// <summary>The holder's Deny is the Actor's refusal, in words that name the record, and the holder keeps the scope.</summary>
    [Fact]
    public async Task TheActorIsRefusedWhenTheStaffHolderOfAnImageRecordDeclines()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var mcpFactory = WithAutomationMcp(factory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, "automation.intake");
        var (imageIntakeId, version) = await RegisterRecordAsync(mcpFactory, client, token, "ask-decline");
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
        var held = await ClaimAsStaffAsync(mcpFactory, imageIntakeId, version, staff);

        var call = PostMcpAsync(client, token, AskPayload(21, imageIntakeId, version, "mcp:image-ask-decline"));
        var request = await RecordEditTestDriver.WaitForPendingRequestAsync(
            mcpFactory, EditScopeKind.ImageIntake, imageIntakeId, staff, call);
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IEditScopeRequests>().AnswerRequestAsync(
                new(EditScopeKind.ImageIntake, imageIntakeId, staff, request.Id,
                    CaseEditRequestAnswer.Declined, held.Token),
                CancellationToken.None);
        }

        using var response = await call;
        Assert.Contains(
            "Refused: the member of staff editing this Image Intake record declined",
            await ReadErrorTextAsync(response),
            StringComparison.Ordinal);
        await using var after = mcpFactory.Services.CreateAsyncScope();
        await after.ServiceProvider.GetRequiredService<IEditScopeLeases>().HeartbeatAsync(
            new(EditScopeKind.ImageIntake, imageIntakeId, staff, held.Token),
            CancellationToken.None);
    }

    /// <summary>
    /// A Vehicle images record is found by its exact reference or by its registration in every state,
    /// as the Cases page's Search finds it (Awaiting instruction, Merged, Staff-closed, each with its
    /// associated Case), and a registration shared by several records pages on a cursor tied to the
    /// lookup. The unfiltered list stays the awaiting-instruction queue.
    /// </summary>
    [Fact]
    public async Task AVehicleImagesRecordIsFoundByItsReferenceOrItsRegistrationInEveryState()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        using var host = WithAutomationMcp(factory);
        using var staff = IntakeWebDriver.CreateClient(host);
        using var client = host.CreateClient();
        var token = await RequestTokenAsync(client, "automation.intake");
        var (awaitingId, _) = await RegisterRecordAsync(host, client, token, "find-awaiting");
        var (closedId, closedVersion) = await RegisterRecordAsync(host, client, token, "find-closed");
        var (mergedId, _) = await RegisterRecordAsync(host, client, token, "find-merged");

        using (var closed = await PostMcpAsync(client, token, ToolCallPayload(10, "pegasus_image_intake_action", new
        {
            imageIntakeId = closedId, action = "close", expectedVersion = closedVersion, reason = "No instruction.",
            operationKey = "mcp:find-close"
        })))
        {
            Assert.Equal("StaffClosed", (await ReadStructuredContentAsync(closed)).GetProperty("state").GetString());
        }

        Guid caseId;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            var none = CancellationToken.None;
            var record = (await services.GetRequiredService<IImageIntakeQueries>().GetAsync(mergedId, none))!;
            var receipt = (await services.GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(record.Record.Origin.ReceiptId, none))!;
            var actor = ActionActor.Staff(Pegasus.Web.Authentication.DevelopmentOfflineIdentity.AdministratorId,
                [StaffRole.Administrator]);
            caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(host, staff, "XY34 ZZZ", "MCP-FIND");
            var lease = await ImageIntakePersistenceTests.ClaimLeaseAsync(services, caseId, actor, "find-lease");
            await services.GetRequiredService<ILinkIntake>().ExecuteAsync(new(
                receipt.Id, caseId, receipt.Version, lease.Version, lease.Token, actor,
                "find-link", "Staff confirmed the destination."), none);
        }

        // Registration, one record at a time: every record is reached once, in every state, and the
        // cursor ends.
        var found = new Dictionary<Guid, JsonElement>();
        string? cursor = null;
        for (var rpcId = 20; rpcId < 26; rpcId++)
        {
            using var response = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_image_intake_list", new
            {
                registration = "ef56 ghi", limit = 1, cursor
            }));
            var page = await ReadStructuredContentAsync(response);
            var item = Assert.Single(page.GetProperty("items").EnumerateArray());
            Assert.True(found.TryAdd(item.GetProperty("id").GetGuid(), item.Clone()));
            cursor = page.TryGetProperty("nextCursor", out var next) && next.ValueKind == JsonValueKind.String
                ? next.GetString()
                : null;
            if (cursor is null)
            {
                break;
            }
        }

        Assert.Equal(new[] { awaitingId, closedId, mergedId }.Order(), found.Keys.Order());
        Assert.Equal("AwaitingInstruction", found[awaitingId].GetProperty("state").GetString());
        Assert.Equal("StaffClosed", found[closedId].GetProperty("state").GetString());
        Assert.Equal("No instruction.", found[closedId].GetProperty("closureReason").GetString());
        Assert.Equal("MergedIntoInstructionCase", found[mergedId].GetProperty("state").GetString());
        Assert.Equal(caseId, found[mergedId].GetProperty("associatedCaseId").GetGuid());
        Assert.False(string.IsNullOrWhiteSpace(found[mergedId].GetProperty("associatedCaseReference").GetString()));

        // An exact reference finds a closed and a merged record, which the awaiting queue omits.
        foreach (var (rpcId, id) in new[] { (30, closedId), (31, mergedId) })
        {
            var reference = found[id].GetProperty("reference").GetString();
            using var response = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_image_intake_list", new
            {
                reference = reference!.ToLowerInvariant() + " "
            }));
            Assert.Equal(
                id,
                Assert.Single((await ReadStructuredContentAsync(response)).GetProperty("items").EnumerateArray())
                    .GetProperty("id").GetGuid());
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(32, "pegasus_image_intake_list", new { })))
        {
            var queue = await ReadStructuredContentAsync(response);
            var ids = queue.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetGuid()).ToArray();
            Assert.Contains(awaitingId, ids);
            Assert.DoesNotContain(closedId, ids);
            Assert.DoesNotContain(mergedId, ids);
        }

        using (var response = await PostMcpAsync(client, token,
            ToolCallPayload(33, "pegasus_image_intake_list", new { reference = "ZZ99ZZZ-01" })))
        {
            Assert.Empty((await ReadStructuredContentAsync(response)).GetProperty("items").EnumerateArray());
        }
        // Both together list what either one finds, each record once.
        var closedReference = found[closedId].GetProperty("reference").GetString();
        foreach (var (rpcId, registration, expected) in new[]
        {
            (34, "ef56 ghi", new[] { awaitingId, closedId, mergedId }),
            (39, "zz99 zzz", new[] { closedId }),
        })
        {
            using var response = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_image_intake_list", new
            {
                reference = closedReference, registration
            }));
            Assert.Equal(
                expected.Order(),
                (await ReadStructuredContentAsync(response)).GetProperty("items").EnumerateArray()
                    .Select(item => item.GetProperty("id").GetGuid()).Order());
        }

        // A cursor belongs to its lookup: another registration, a reference, or the plain queue refuse it.
        string? firstCursor;
        using (var response = await PostMcpAsync(client, token,
            ToolCallPayload(35, "pegasus_image_intake_list", new { registration = "ef56 ghi", limit = 1 })))
        {
            firstCursor = (await ReadStructuredContentAsync(response)).GetProperty("nextCursor").GetString();
        }
        Assert.NotNull(firstCursor);
        foreach (var (rpcId, arguments) in new (int, object)[]
        {
            (36, new { registration = "ab12 cde", cursor = firstCursor }),
            (37, new { reference = "EF56GHI-01", cursor = firstCursor }),
            (38, new { cursor = firstCursor }),
        })
        {
            using var response = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_image_intake_list", arguments));
            _ = await ReadErrorTextAsync(response);
        }

        // An id from a lookup opens in the getter whatever its state.
        using (var response = await PostMcpAsync(client, token,
            ToolCallPayload(39, "pegasus_image_intake_get", new { imageIntakeId = closedId })))
        {
            Assert.Equal("StaffClosed", (await ReadStructuredContentAsync(response)).GetProperty("state").GetString());
        }
    }

    private static string AskPayload(int rpcId, Guid imageIntakeId, long version, string operationKey) =>
        ToolCallPayload(rpcId, "pegasus_edit_begin", new
        {
            recordKind = "ImageIntake",
            recordId = imageIntakeId,
            expectedVersion = version,
            operationKey,
            takeOver = true
        });

    /// <summary>A registered Vehicle images record and the version the Actor reads it at.</summary>
    private static async Task<(Guid Id, long Version)> RegisterRecordAsync(
        WebApplicationFactory<Program> mcpFactory,
        HttpClient client,
        string token,
        string key)
    {
        using var staff = IntakeWebDriver.CreateClient(mcpFactory);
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
        await using var scope = mcpFactory.Services.CreateAsyncScope();
        var detail = await scope.ServiceProvider.GetRequiredService<IImageIntakeQueries>()
            .GetAsync(imageIntakeId, CancellationToken.None);
        return (imageIntakeId, detail!.LifecycleVersion);
    }

    private static async Task<EditScopeLease> ClaimAsStaffAsync(
        WebApplicationFactory<Program> factory,
        Guid imageIntakeId,
        long version,
        ActionActor staff)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IEditScopeLeases>().ClaimAsync(
            new(EditScopeKind.ImageIntake, imageIntakeId, version, staff, $"staff-held:{Guid.NewGuid():N}"),
            CancellationToken.None);
    }

    [Fact]
    public async Task TheActorDecidesAnUploadOfSeveralFilesAsItsPageDoes()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var mcpFactory = WithAutomationMcp(factory);
        using var staff = IntakeWebDriver.CreateClient(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var form = await IntakeWebDriver.GetUploadFormTokensAsync(staff);
        var upload = await IntakeWebDriver.PostUploadManyAsync(
            staff,
            form.AntiforgeryToken,
            form.ExternalReceiptToken,
            [
                ("overview.png", "image/png", Convert.FromBase64String(MultiFormatFixture.TinyPngBase64)),
                ("close-up.png", "image/png", Convert.FromBase64String(MultiFormatFixture.TinyPngBase64))
            ]);
        Assert.Equal(HttpStatusCode.Redirect, upload.StatusCode);
        var groupId = Guid.Parse(upload.Location!.OriginalString.Split('/').Last());
        await IntakeWebDriver.ProcessQueuedAsync(mcpFactory, upload);
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(scope.ServiceProvider);
        }

        var token = await RequestTokenAsync(client, "automation.intake");
        var group = await GetGroupAsync(client, token, groupId, rpcId: 1);
        Assert.Equal(2, group.GetProperty("members").GetArrayLength());
        Assert.False(group.GetProperty("isDiscarded").GetBoolean());
        var firstReceiptId = group.GetProperty("members")[0].GetProperty("receiptId").GetGuid();

        // Attach names every file of the upload; a roster missing one is refused.
        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_upload_group_action", new
        {
            groupId,
            action = "attach",
            caseId = Guid.NewGuid(),
            expectedCaseVersion = 0,
            receiptVersions = new[] { new { receiptId = firstReceiptId, version = 0L } },
            operationKey = "mcp:upload-attach-partial"
        })))
        {
            Assert.Contains("This submission is incomplete or a file is not ready.", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        // Neither file is a possible match, so Leave declines no image match
        // here and is refused, writing nothing.
        Assert.False(group.GetProperty("canLeave").GetBoolean());
        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_upload_group_action", new
        {
            groupId,
            action = "leave",
            operationKey = "mcp:upload-leave"
        })))
        {
            Assert.Contains(
                "leave is not offered on this upload; pegasus_upload_group_get says whether it is.",
                await ReadErrorTextAsync(refused),
                StringComparison.Ordinal);
        }

        group = await GetGroupAsync(client, token, groupId, rpcId: 4);
        Assert.False(group.GetProperty("imageMatchDeclined").GetBoolean());
        Assert.True(group.GetProperty("canDiscard").GetBoolean());
        var groupVersion = group.GetProperty("version").GetInt64();
        var discardVersions = group.GetProperty("discardVersions").EnumerateArray()
            .Select(item => new
            {
                receiptId = item.GetProperty("receiptId").GetGuid(),
                version = item.GetProperty("version").GetInt64()
            })
            .ToArray();
        Assert.Equal(2, discardVersions.Length);

        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_upload_group_action", new
        {
            groupId,
            action = "discard",
            expectedGroupVersion = groupVersion + 1,
            receiptVersions = discardVersions,
            operationKey = "mcp:upload-discard-stale"
        })))
        {
            Assert.Contains("This submission changed or is still being processed.", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(6, "pegasus_upload_group_action", new
        {
            groupId,
            action = "discard",
            expectedGroupVersion = groupVersion,
            receiptVersions = discardVersions,
            operationKey = "mcp:upload-discard"
        })))
        {
            var discarded = await ReadStructuredContentAsync(response);
            Assert.True(discarded.GetProperty("group").GetProperty("isDiscarded").GetBoolean());
            Assert.False(discarded.GetProperty("group").GetProperty("canDiscard").GetBoolean());
        }

        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            var stored = await scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>()
                .GetAsync(groupId, CancellationToken.None);
            Assert.NotNull(stored!.Discard);
            Assert.Equal(ClientId, stored.Discard.ActorSubjectId);
        }
    }

    /// <summary>
    /// Automation upload-group tools follow the same partial-failure rule as
    /// the upload group page: once every file is terminal and at least one
    /// completed, <c>canAttach</c> and <c>canDiscard</c> are offered over the
    /// completed receipt roster; <c>attach</c> adds the completed files while
    /// leaving the failed original unlinked.
    /// </summary>
    [Fact]
    public async Task TheActorCanAttachCompletedMembersOfATerminalGroupWithAFailedSibling()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var mcpFactory = WithAutomationMcp(factory);
        using var staff = IntakeWebDriver.CreateClient(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            mcpFactory, staff, "MP24 GRP", "MCP-PARTIAL-01");
        var png = Convert.FromBase64String(MultiFormatFixture.TinyPngBase64);
        var form = await IntakeWebDriver.GetUploadFormTokensAsync(staff);
        var upload = await IntakeWebDriver.PostUploadManyAsync(
            staff,
            form.AntiforgeryToken,
            form.ExternalReceiptToken,
            [("good.png", "image/png", png), ("failed.png", "image/png", png), ("another.png", "image/png", png)]);
        var groupId = Guid.Parse(upload.Location!.OriginalString.Split('/').Last());
        await IntakeWebDriver.ProcessQueuedAsync(mcpFactory, upload);
        Guid[] completedReceiptIds;
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(scope.ServiceProvider);
            var storedGroup = (await scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>()
                .GetAsync(groupId, CancellationToken.None))!;
            var statuses = scope.ServiceProvider.GetRequiredService<IQueuedIntakeStatusQueries>();
            completedReceiptIds =
            [
                (await statuses.GetAsync(storedGroup.Members[0].StagedReceiptId, CancellationToken.None))!.ProcessedReceiptId!.Value,
                (await statuses.GetAsync(storedGroup.Members[2].StagedReceiptId, CancellationToken.None))!.ProcessedReceiptId!.Value
            ];
            var failedStagedId = storedGroup.Members[1].StagedReceiptId;
            await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE IntakeWorkItems SET State = {"failed"}, ProcessedReceiptId = NULL, FailureCode = {"processing_failed"} WHERE StagedReceiptId = {failedStagedId}");
        }

        var token = await RequestTokenAsync(client, "automation.intake");
        var group = await GetGroupAsync(client, token, groupId, rpcId: 1);
        Assert.True(group.GetProperty("canAttach").GetBoolean());
        Assert.True(group.GetProperty("canDiscard").GetBoolean());
        var attachVersions = group.GetProperty("attachVersions").EnumerateArray()
            .Select(item => new
            {
                receiptId = item.GetProperty("receiptId").GetGuid(),
                version = item.GetProperty("version").GetInt64()
            })
            .ToArray();
        Assert.Equal(completedReceiptIds.Order(), attachVersions.Select(item => item.receiptId).Order());
        Assert.Equal(2, group.GetProperty("discardVersions").GetArrayLength());

        long caseVersion;
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            var workflow = await scope.ServiceProvider.GetRequiredService<ICaseWorkflowStore>()
                .GetAsync(caseId, CancellationToken.None);
            caseVersion = workflow!.Version;
        }

        var attach = new
        {
            groupId,
            action = "attach",
            caseId,
            expectedCaseVersion = caseVersion,
            receiptVersions = attachVersions,
            operationKey = "mcp:upload-attach-with-failed-sibling"
        };
        for (var call = 2; call <= 3; call++)
        {
            using var response = await PostMcpAsync(client, token, ToolCallPayload(call, "pegasus_upload_group_action", attach));
            var attached = await ReadStructuredContentAsync(response);
            Assert.Equal(caseId, attached.GetProperty("caseId").GetGuid());
        }

        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            var receipts = scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>();
            foreach (var id in completedReceiptIds)
            {
                Assert.Equal(caseId, (await receipts.GetAsync(id, CancellationToken.None))!.CurrentCaseId);
            }
            var workflow = await scope.ServiceProvider.GetRequiredService<ICaseWorkflowStore>()
                .GetAsync(caseId, CancellationToken.None);
            Assert.Equal(caseVersion + 2, workflow!.Version);
            var item = await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>()
                .GetByOriginAsync(UnidentifiedOrigin.SubmissionGroup(groupId), CancellationToken.None);
            Assert.Equal(UnidentifiedState.Open, item!.State);
        }

        // Negative control: a failed sibling that already has a linked receipt blocks both canAttach and canDiscard.
        var caseId2 = await ImageIntakeTestData.SeedInstructionCaseAsync(
            mcpFactory, staff, "PF24 MCP", "PARTIAL-MCP-002");
        var form2 = await IntakeWebDriver.GetUploadFormTokensAsync(staff);
        byte[] png2 = [.. png, 2];
        var upload2 = await IntakeWebDriver.PostUploadManyAsync(
            staff,
            form2.AntiforgeryToken,
            form2.ExternalReceiptToken,
            [("open.png", "image/png", png2), ("failed-linked.png", "image/png", png2)]);
        var groupId2 = Guid.Parse(upload2.Location!.OriginalString.Split('/').Last());
        await IntakeWebDriver.ProcessQueuedAsync(mcpFactory, upload2);
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(scope.ServiceProvider);
            var storedGroup = (await scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>()
                .GetAsync(groupId2, CancellationToken.None))!;
            var status1 = (await scope.ServiceProvider.GetRequiredService<IQueuedIntakeStatusQueries>()
                .GetAsync(storedGroup.Members[1].StagedReceiptId, CancellationToken.None))!;
            var linkedReceiptId = status1.ProcessedReceiptId!.Value;
            var linkedReceipt = (await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(linkedReceiptId, CancellationToken.None))!;
            var actor = ActionActor.Staff(Pegasus.Web.Authentication.DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
            var workflow = await scope.ServiceProvider.GetRequiredService<ICaseWorkflowStore>()
                .GetAsync(caseId2, CancellationToken.None);
            var lease = await scope.ServiceProvider.GetRequiredService<CaseEditLeases>().ClaimAsync(
                new(caseId2, workflow!.Version, actor, "mcp-failed-linked-lease"),
                CancellationToken.None);
            await scope.ServiceProvider.GetRequiredService<ILinkIntake>().ExecuteAsync(
                new(linkedReceiptId, caseId2, linkedReceipt.Version, lease.Version, lease.Token, actor,
                    "mcp-failed-linked-link", "Linked before post-association failure."));
            var failedStagedId = storedGroup.Members[1].StagedReceiptId;
            await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE IntakeWorkItems SET State = {"failed"}, FailureCode = {"processing_failed"} WHERE StagedReceiptId = {failedStagedId}");
        }

        var blockedGroup = await GetGroupAsync(client, token, groupId2, rpcId: 4);
        Assert.False(blockedGroup.GetProperty("canAttach").GetBoolean());
        Assert.False(blockedGroup.GetProperty("canDiscard").GetBoolean());
    }

    /// <summary>
    /// MCP upload-group actions enforce the same persisted-destination rule on
    /// failed siblings as the Web page and Discard store: a persisted succeeded
    /// allocation or Image registration refuses both <c>attach</c> and
    /// <c>discard</c>, while a bare <c>case_created</c> reader decision with no
    /// persisted destination allows <c>attach</c> on the completed sibling.
    /// </summary>
    [Theory]
    [InlineData("allocation", true)]
    [InlineData("image", true)]
    [InlineData("image-group-member", true)]
    [InlineData("bare-case-created", false)]
    public async Task FailedSiblingPersistedDestinationRulesGateMcpAttachAndDiscard(
        string scenario,
        bool expectBlocked)
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: scenario == "image-group-member"
                ? new FakeVrmRecognitionEngine("FD24REG")
                : new FakeVrmRecognitionEngine());
        using var mcpFactory = WithAutomationMcp(factory);
        using var staff = IntakeWebDriver.CreateClient(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            mcpFactory, staff, "FD24 MCP", $"MCP-{scenario.ToUpperInvariant()}");
        var png = Convert.FromBase64String(MultiFormatFixture.TinyPngBase64);
        var form = await IntakeWebDriver.GetUploadFormTokensAsync(staff);
        var upload = await IntakeWebDriver.PostUploadManyAsync(
            staff,
            form.AntiforgeryToken,
            form.ExternalReceiptToken,
            [("completed.png", "image/png", png), ("failed-sibling.png", "image/png", png)]);
        var groupId = Guid.Parse(upload.Location!.OriginalString.Split('/').Last());
        await IntakeWebDriver.ProcessQueuedAsync(mcpFactory, upload);

        Guid openReceiptId;
        long openReceiptVersion;
        long groupVersion;
        long caseVersion;
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(scope.ServiceProvider);
            var storedGroup = (await scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>()
                .GetAsync(groupId, CancellationToken.None))!;
            groupVersion = storedGroup.Version;
            var statuses = scope.ServiceProvider.GetRequiredService<IQueuedIntakeStatusQueries>();
            var receipts = scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>();
            openReceiptId = (await statuses.GetAsync(storedGroup.Members[0].StagedReceiptId, CancellationToken.None))!
                .ProcessedReceiptId!.Value;
            openReceiptVersion = (await receipts.GetAsync(openReceiptId, CancellationToken.None))!.Version;
            var failedStagedId = storedGroup.Members[1].StagedReceiptId;
            var failedReceiptId = (await statuses.GetAsync(failedStagedId, CancellationToken.None))!
                .ProcessedReceiptId!.Value;
            caseVersion = (await scope.ServiceProvider.GetRequiredService<ICaseWorkflowStore>()
                .GetAsync(caseId, CancellationToken.None))!.Version;

            await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE IntakeWorkItems SET State = {"failed"}, FailureCode = {"processing_failed"} WHERE StagedReceiptId = {failedStagedId}");
            if (scenario == "allocation")
            {
                db.IntakeAllocationAttempts.Add(new()
                {
                    Id = Guid.NewGuid(), IntakeReceiptId = failedReceiptId, AttemptNumber = 1,
                    Kind = "automatic", Status = "succeeded", ExpectedReceiptVersion = 0,
                    PrincipalCode = "QDOS", ActorKind = nameof(ActorKind.SystemWorker),
                    ActorSubjectId = "test-worker",
                    ActorRolesJson = "[]", OperationKey = $"mcp-alloc:{failedReceiptId:N}",
                    CommandHash = new string('a', 64), Reason = "seed",
                    StartedAtUtc = IntakeWebApplicationFactory.FixedUtcNow,
                    CompletedAtUtc = IntakeWebApplicationFactory.FixedUtcNow
                });
                await db.SaveChangesAsync();
            }
            else if (scenario == "image")
            {
                db.ImageIntakes.Add(new()
                {
                    Id = Guid.NewGuid(), OriginReceiptId = failedReceiptId, SourceChannel = "manual_upload",
                    ExternalReceiptToken = $"mcp-img-{failedReceiptId:N}", SourceHash = new string('b', 64),
                    EvaluationRevisionId = Guid.NewGuid(), SubmissionGroupId = null,
                    NormalizedVehicleRegistration = "FD24MCP", ImageIntakeReference = $"IMG-MCP-{failedReceiptId:N}"[..18],
                    CreatedAtUtc = IntakeWebApplicationFactory.FixedUtcNow, CreatedByActorKind = "Staff",
                    CreatedByActorSubjectId = Pegasus.Web.Authentication.DevelopmentOfflineIdentity.AdministratorId.ToString("D"),
                    Reason = "seed", CreationOperationKey = $"mcp-img:{failedReceiptId:N}",
                    RequestFingerprint = new string('b', 64), LifecycleState = "awaiting_instruction",
                    LifecycleVersion = 1, CustodyState = "pending"
                });
                await db.SaveChangesAsync();
            }
            else if (scenario == "image-group-member")
            {
                // Both photos were registered into one Vehicle images record
                // (member 0 as origin, member 1 as registered non-origin member)
                // before member 1 failed on a later pass.
                var registration = await db.ImageIntakes.AsNoTracking()
                    .SingleAsync(item => item.SubmissionGroupId == groupId);
                Assert.Equal(openReceiptId, registration.OriginReceiptId);
                Assert.NotEqual(failedReceiptId, registration.OriginReceiptId);
            }
            else
            {
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE IntakeReceipts SET Decision = {"case_created"} WHERE Id = {failedReceiptId}");
            }
        }

        var token = await RequestTokenAsync(client, "automation.intake");
        var detail = await GetGroupAsync(client, token, groupId, rpcId: 1);
        var versions = new[] { new { receiptId = openReceiptId, version = openReceiptVersion } };

        if (expectBlocked)
        {
            Assert.False(detail.GetProperty("canAttach").GetBoolean());
            Assert.False(detail.GetProperty("canDiscard").GetBoolean());
            using (var attachRefused = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_upload_group_action", new
            {
                groupId,
                action = "attach",
                caseId,
                expectedCaseVersion = caseVersion,
                receiptVersions = versions,
                operationKey = $"mcp:blocked-attach-{scenario}"
            })))
            {
                Assert.Contains("This submission is incomplete or a file is not ready.", await ReadErrorTextAsync(attachRefused), StringComparison.Ordinal);
            }
            using (var discardRefused = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_upload_group_action", new
            {
                groupId,
                action = "discard",
                expectedGroupVersion = groupVersion,
                receiptVersions = versions,
                operationKey = $"mcp:blocked-discard-{scenario}"
            })))
            {
                Assert.Contains("This submission changed or is still being processed.", await ReadErrorTextAsync(discardRefused), StringComparison.Ordinal);
            }
        }
        else
        {
            Assert.True(detail.GetProperty("canAttach").GetBoolean());
            Assert.True(detail.GetProperty("canDiscard").GetBoolean());
            using var attached = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_upload_group_action", new
            {
                groupId,
                action = "attach",
                caseId,
                expectedCaseVersion = caseVersion,
                receiptVersions = versions,
                operationKey = "mcp:bare-decision-attach"
            }));
            var content = await ReadStructuredContentAsync(attached);
            Assert.Equal(caseId, content.GetProperty("caseId").GetGuid());
            await using var scope = mcpFactory.Services.CreateAsyncScope();
            var receipt = await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(openReceiptId, CancellationToken.None);
            Assert.Equal(caseId, receipt!.CurrentCaseId);
        }
    }

    /// <summary>
    /// An uploaded image whose read matched a Case registers straight away as a
    /// Vehicle images record (no 2-hour match wait); Leave is no longer offered
    /// once registered.
    /// </summary>
    [Fact]
    public async Task AMatchedImageUploadRegistersImmediatelyAndRefusesLeave()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine("AB12CDE"));
        using var mcpFactory = WithAutomationMcp(factory);
        using var staff = IntakeWebDriver.CreateClient(mcpFactory);
        using var client = mcpFactory.CreateClient();
        _ = await ImageIntakeTestData.SeedInstructionCaseAsync(mcpFactory, staff, "AB12 CDE", "MCP-LEAVE-01");
        var upload = await IntakeWebDriver.UploadAndProcessAsync(
            mcpFactory,
            staff,
            "vehicle.png",
            "image/png",
            Convert.FromBase64String(MultiFormatFixture.TinyPngBase64),
            Guid.NewGuid().ToString("N"));
        var groupId = await UploadGroupIdAsync(mcpFactory, IntakeWebDriver.ReceiptId(upload));
        var token = await RequestTokenAsync(client, "automation.intake");

        var group = await GetGroupAsync(client, token, groupId, rpcId: 1);
        Assert.Equal("ImageCaseRegistered", Assert.Single(group.GetProperty("members").EnumerateArray()).GetProperty("outcome").GetString());
        Assert.False(group.GetProperty("canLeave").GetBoolean());
        Assert.False(group.GetProperty("imageMatchDeclined").GetBoolean());

        using var refused = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_upload_group_action", new
        {
            groupId,
            action = "leave",
            operationKey = "mcp:upload-leave-after-register"
        }));
        Assert.Contains(
            "leave is not offered on this upload; pegasus_upload_group_get says whether it is.",
            await ReadErrorTextAsync(refused),
            StringComparison.Ordinal);
    }

    private static async Task<Guid> UploadGroupIdAsync(
        WebApplicationFactory<Program> factory,
        Guid receiptId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var receipt = await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(receiptId, CancellationToken.None);
        var group = await scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>()
            .FindForMemberSourceAsync(receipt!.SourceIdentity, CancellationToken.None);
        return Assert.IsType<IntakeSubmissionGroup>(group).Id;
    }

    private static async Task<JsonElement> GetGroupAsync(HttpClient client, string token, Guid groupId, int rpcId)
    {
        using var response = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_upload_group_get", new { groupId }));
        return await ReadStructuredContentAsync(response);
    }

    /// <summary>A key that dismissed one reading of an item is refused for another, which stays pending.</summary>
    [Fact]
    public async Task ADismissalKeyAlreadyUsedForAnotherReadingOfTheItemIsRefused()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine("AB12CDE", confidence: 0.5));
        using var mcpFactory = WithAutomationMcp(factory);
        using var staff = IntakeWebDriver.CreateClient(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var upload = await IntakeWebDriver.UploadAndProcessAsync(
            mcpFactory,
            staff,
            "vehicle.png",
            "image/png",
            Convert.FromBase64String(MultiFormatFixture.TinyPngBase64),
            Guid.NewGuid().ToString("N"));
        var receiptId = IntakeWebDriver.ReceiptId(upload);
        var reference = await UnidentifiedReferenceAsync(mcpFactory, receiptId);
        await using var scope = mcpFactory.Services.CreateAsyncScope();
        var suggestions = scope.ServiceProvider.GetRequiredService<IVrmSuggestionStore>();
        var first = Assert.Single(await suggestions.ListForReceiptAsync(receiptId, CancellationToken.None));
        var second = await suggestions.RecordAsync(
            new ImageVrmSuggestionDraft(
                receiptId,
                first.IntakeAssetId,
                first.StorageKey,
                first.ContentHash,
                first.EngineKey,
                first.EngineVersion,
                first.ModelHashes,
                VrmRecognitionOutcomeKind.Suggested,
                "XY34ZZZ",
                0.5,
                null,
                null,
                $"ingress-second-reading:{receiptId:N}"),
            CancellationToken.None);
        var token = await RequestTokenAsync(client, "automation.intake");
        Task<HttpResponseMessage> DismissAsync(int rpcId, Guid readingId, string operationKey) =>
            PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_unidentified_action", new
            {
                reference,
                action = "dismiss_reading",
                reason = "No plate is visible.",
                readingId,
                operationKey
            }));

        using (var dismissed = await DismissAsync(1, first.Id, "mcp:dismiss-one"))
        {
            Assert.False((await ReadStructuredContentAsync(dismissed)).GetProperty("isReplay").GetBoolean());
        }
        using (var refused = await DismissAsync(2, second.Id, "mcp:dismiss-one"))
        {
            Assert.Contains(
                "already used for a different Unidentified request",
                await ReadErrorTextAsync(refused),
                StringComparison.Ordinal);
        }
        // A call already past the tool's own look at the key is refused by the write.
        await Assert.ThrowsAsync<UnidentifiedOperationConflictException>(() => suggestions.SetDispositionAsync(
            new(second.Id, ImageVrmSuggestionDisposition.Dismissed, ActionActor.Automation(ClientId),
                "No plate is visible.", "mcp:dismiss-one")
            {
                CallerRequestHash = new string('a', 64)
            },
            CancellationToken.None));
        Assert.Equal(
            ImageVrmSuggestionDisposition.Pending,
            Assert.Single(
                await suggestions.ListForReceiptAsync(receiptId, CancellationToken.None),
                reading => reading.Id == second.Id).Disposition);

        using (var repeat = await DismissAsync(3, first.Id, "mcp:dismiss-one"))
        {
            Assert.True((await ReadStructuredContentAsync(repeat)).GetProperty("isReplay").GetBoolean());
        }
        using var another = await DismissAsync(4, second.Id, "mcp:dismiss-two");
        Assert.Equal(
            "Dismissed",
            (await ReadStructuredContentAsync(another)).GetProperty("reading").GetProperty("disposition").GetString());
    }

    /// <summary>
    /// A second, unread reading on the received item's image: one Dismiss is
    /// not offered on, as no plate was read from it.
    /// </summary>
    private static async Task<Guid> RecordUnreadReadingAsync(
        WebApplicationFactory<Program> factory,
        Guid receiptId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var suggestions = scope.ServiceProvider.GetRequiredService<IVrmSuggestionStore>();
        var read = Assert.Single(await suggestions.ListForReceiptAsync(receiptId, CancellationToken.None));
        var unread = await suggestions.RecordAsync(
            new ImageVrmSuggestionDraft(
                receiptId,
                read.IntakeAssetId,
                read.StorageKey,
                read.ContentHash,
                read.EngineKey,
                read.EngineVersion,
                read.ModelHashes,
                VrmRecognitionOutcomeKind.NoReadableResult,
                null,
                null,
                null,
                null,
                $"ingress-unread-reading:{receiptId:N}"),
            CancellationToken.None);
        return unread.Id;
    }

    private static async Task<string> UnidentifiedReferenceAsync(
        WebApplicationFactory<Program> factory,
        Guid receiptId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var item = await scope.ServiceProvider
            .GetRequiredService<IUnidentifiedStore>()
            .GetByOriginAsync(UnidentifiedOrigin.Receipt(receiptId), CancellationToken.None);
        var open = Assert.IsType<UnidentifiedItem>(item);
        Assert.Equal(UnidentifiedState.Open, open.State);
        return open.Reference;
    }
}
