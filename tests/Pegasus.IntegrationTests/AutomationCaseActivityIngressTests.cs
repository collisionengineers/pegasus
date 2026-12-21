using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using Pegasus.Core.Cases;
using Pegasus.Core.Actors;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Authentication;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;
using static Pegasus.IntegrationTests.DesktopSignInTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Case activity through the Automation MCP (G2 of #2875): notes, history, queries and alerts
/// read back, and the alert, pin and urgency acts taken by a member of staff and by the Automation
/// Actor, each under its own identity.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class AutomationCaseActivityIngressTests
{
    [Fact]
    public async Task AMemberOfStaffRaisesAcknowledgesPinsAndMarksUrgentThroughTheTools()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var host = WithDesktopSignIn(factory);
        using var desktop = CreateConnector(host);
        var (staffId, token) = await SignedInStaffAsync(host, desktop, "desktop-activity", StaffRole.Engineer);
        var caseId = await SeedAcceptedCaseAsync(host);
        var rpc = 0;

        // A note pinned as it is added reads back pinned, among the Notes, under the id it answered.
        Guid noteId;
        using (var noted = await PostMcpAsync(desktop, token, ToolCallPayload(++rpc, "pegasus_case_note_add", new
        {
            caseId, operationKey = "mcp:activity-note", note = "Parts ordered.", pin = true
        })))
        {
            var added = await ReadStructuredContentAsync(noted);
            Assert.Equal(caseId, added.GetProperty("caseId").GetGuid());
            noteId = added.GetProperty("noteId").GetGuid();
        }

        long version;
        using (var read = await PostMcpAsync(desktop, token, ToolCallPayload(++rpc, "pegasus_case_activity_get", new { caseId })))
        {
            var activity = await ReadStructuredContentAsync(read);
            version = activity.GetProperty("caseVersion").GetInt64();
            Assert.False(activity.GetProperty("isUrgent").GetBoolean());
            Assert.True(activity.GetProperty("canManageAlerts").GetBoolean());
            Assert.True(activity.GetProperty("canAcknowledgeAlerts").GetBoolean());
            Assert.True(activity.GetProperty("canPinNotes").GetBoolean());
            var note = Assert.Single(
                activity.GetProperty("notes").GetProperty("items").EnumerateArray(),
                entry => entry.GetProperty("text").GetString() == "Parts ordered.");
            Assert.True(note.GetProperty("pinned").GetBoolean());
            Assert.Equal(noteId, note.GetProperty("entryId").GetGuid());
        }

        using (var unpinned = await PostMcpAsync(desktop, token, ToolCallPayload(++rpc, "pegasus_case_activity_action", new
        {
            caseId, operationKey = "mcp:activity-unpin", action = "unpin_note", noteId
        })))
        {
            Assert.Equal("unpin_note", (await ReadStructuredContentAsync(unpinned)).GetProperty("action").GetString());
        }

        // A raised alert answers the id the list reads back, and the same act under the same key
        // raises no second alert; other words under that key are refused.
        Guid alertId;
        using (var raised = await PostMcpAsync(desktop, token, ToolCallPayload(++rpc, "pegasus_case_activity_action", new
        {
            caseId, operationKey = "mcp:activity-raise", action = "raise_alert", text = "Do not send before the garage rings."
        })))
        {
            alertId = (await ReadStructuredContentAsync(raised)).GetProperty("alertId").GetGuid();
        }

        foreach (var (words, again) in new[] { ("Do not send before the garage rings.", true), ("Anything else.", false) })
        {
            using var repeated = await PostMcpAsync(desktop, token, ToolCallPayload(++rpc, "pegasus_case_activity_action", new
            {
                caseId, operationKey = "mcp:activity-raise", action = "raise_alert", text = words
            }));
            if (again)
            {
                Assert.Equal(alertId, (await ReadStructuredContentAsync(repeated)).GetProperty("alertId").GetGuid());
            }
            else
            {
                Assert.Contains("different Case action", await RefusalAsync(repeated), StringComparison.Ordinal);
            }
        }

        using (var read = await PostMcpAsync(desktop, token, ToolCallPayload(++rpc, "pegasus_case_activity_get", new { caseId })))
        {
            var activity = await ReadStructuredContentAsync(read);
            var note = Assert.Single(
                activity.GetProperty("notes").GetProperty("items").EnumerateArray(),
                entry => entry.GetProperty("text").GetString() == "Parts ordered.");
            Assert.False(note.GetProperty("pinned").GetBoolean());
            var alert = Assert.Single(activity.GetProperty("activeAlerts").EnumerateArray());
            Assert.Equal(alertId, alert.GetProperty("alertId").GetGuid());
            Assert.Equal("Do not send before the garage rings.", alert.GetProperty("text").GetString());
            Assert.False(alert.GetProperty("acknowledgedByYou").GetBoolean());
        }

        // A second member of staff acknowledges on their own account.
        using var desktopColleague = CreateConnector(host);
        var (_, colleagueToken) = await SignedInStaffAsync(host, desktopColleague, "desktop-activity-colleague", StaffRole.Engineer);
        using (var acknowledged = await PostMcpAsync(desktopColleague, colleagueToken, ToolCallPayload(1, "pegasus_case_activity_action", new
        {
            caseId, operationKey = "mcp:activity-colleague-ack", action = "acknowledge_alert", alertId
        })))
        {
            _ = await ReadStructuredContentAsync(acknowledged);
        }

        using (var acknowledged = await PostMcpAsync(desktop, token, ToolCallPayload(++rpc, "pegasus_case_activity_action", new
        {
            caseId, operationKey = "mcp:activity-ack", action = "acknowledge_alert", alertId
        })))
        {
            _ = await ReadStructuredContentAsync(acknowledged);
        }

        // While a colleague holds the Case's edit lease, an alert can be acknowledged, not raised.
        var (leaseVersion, leaseToken) = await BeginEditAsync(desktopColleague, colleagueToken, caseId, version, 2);
        Assert.Equal(version, leaseVersion);
        using (var read = await PostMcpAsync(desktop, token, ToolCallPayload(++rpc, "pegasus_case_activity_get", new { caseId })))
        {
            var activity = await ReadStructuredContentAsync(read);
            Assert.False(activity.GetProperty("canManageAlerts").GetBoolean());
            Assert.True(activity.GetProperty("canAcknowledgeAlerts").GetBoolean());
            Assert.True(activity.GetProperty("canPinNotes").GetBoolean());
            var alert = Assert.Single(activity.GetProperty("activeAlerts").EnumerateArray());
            Assert.Equal(2, alert.GetProperty("acknowledgedBy").GetInt32());
            Assert.True(alert.GetProperty("acknowledgedByYou").GetBoolean());
        }

        using (var refused = await PostMcpAsync(desktop, token, ToolCallPayload(++rpc, "pegasus_case_activity_action", new
        {
            caseId, operationKey = "mcp:activity-raise-under-lease", action = "raise_alert", text = "Not while a colleague edits."
        })))
        {
            _ = await RefusalAsync(refused);
        }

        using (var acknowledged = await PostMcpAsync(desktop, token, ToolCallPayload(++rpc, "pegasus_case_activity_action", new
        {
            caseId, operationKey = "mcp:activity-ack-under-lease", action = "acknowledge_alert", alertId
        })))
        {
            _ = await ReadStructuredContentAsync(acknowledged);
        }

        using (var ended = await PostMcpAsync(desktopColleague, colleagueToken, ToolCallPayload(3, "pegasus_edit_end", new
        {
            recordKind = "Case", recordId = caseId, editLeaseToken = leaseToken, operationKey = "mcp:activity-lease-end"
        })))
        {
            _ = await ReadStructuredContentAsync(ended);
        }

        // Urgency takes the Case version, and a stale one is refused.
        using (var stale = await PostMcpAsync(desktop, token, ToolCallPayload(++rpc, "pegasus_case_activity_action", new
        {
            caseId, operationKey = "mcp:activity-stale-urgent", action = "mark_urgent", expectedVersion = version + 5
        })))
        {
            Assert.Contains("changed since it was read", await RefusalAsync(stale), StringComparison.Ordinal);
        }

        using (var marked = await PostMcpAsync(desktop, token, ToolCallPayload(++rpc, "pegasus_case_activity_action", new
        {
            caseId, operationKey = "mcp:activity-urgent", action = "mark_urgent", expectedVersion = version
        })))
        {
            _ = await ReadStructuredContentAsync(marked);
        }

        using (var cancelled = await PostMcpAsync(desktop, token, ToolCallPayload(++rpc, "pegasus_case_activity_action", new
        {
            caseId, operationKey = "mcp:activity-cancel", action = "cancel_alert", alertId
        })))
        {
            _ = await ReadStructuredContentAsync(cancelled);
        }

        using (var read = await PostMcpAsync(desktop, token, ToolCallPayload(++rpc, "pegasus_case_activity_get", new { caseId })))
        {
            var activity = await ReadStructuredContentAsync(read);
            Assert.Equal(version + 1, activity.GetProperty("caseVersion").GetInt64());
            Assert.True(activity.GetProperty("isUrgent").GetBoolean());
            Assert.True(activity.GetProperty("canManageAlerts").GetBoolean());
            Assert.Empty(activity.GetProperty("activeAlerts").EnumerateArray());
            var past = Assert.Single(activity.GetProperty("pastAlerts").EnumerateArray());
            Assert.True(past.GetProperty("acknowledgedByYou").GetBoolean());
            Assert.StartsWith("desktop-activity", past.GetProperty("cancelledBy").GetString(), StringComparison.Ordinal);
        }

        // An alert or a note that is not there is refused in so many words rather than as a fault.
        foreach (var missingAct in new[]
        {
            Act(caseId, "mcp:activity-missing-acknowledge", "acknowledge_alert", ("alertId", Guid.NewGuid())),
            Act(caseId, "mcp:activity-missing-cancel", "cancel_alert", ("alertId", Guid.NewGuid())),
            Act(caseId, "mcp:activity-missing-pin", "pin_note", ("noteId", Guid.NewGuid()))
        })
        {
            using var missing = await PostMcpAsync(desktop, token, ToolCallPayload(++rpc, "pegasus_case_activity_action", missingAct));
            var refusal = await RefusalAsync(missing);
            Assert.Contains("was not found", refusal, StringComparison.Ordinal);
            Assert.DoesNotContain("The automation action failed.", refusal, StringComparison.Ordinal);
        }

        // Notes and History page on their own, 50 an entry page, and a page past the end is the last.
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var notes = scope.ServiceProvider.GetRequiredService<IAddCaseNote>();
            var writer = ActionActor.SystemWorker("activity-test");
            for (var index = 0; index < 52; index++)
            {
                await notes.ExecuteAsync(new(caseId, writer, $"activity-bulk:{index}", $"Bulk note {index}."), CancellationToken.None);
            }
        }

        using (var read = await PostMcpAsync(desktop, token, ToolCallPayload(++rpc, "pegasus_case_activity_get", new { caseId, notesPage = 2, historyPage = 9 })))
        {
            var activity = await ReadStructuredContentAsync(read);
            var notes = activity.GetProperty("notes");
            Assert.Equal(53, notes.GetProperty("total").GetInt32());
            Assert.Equal(2, notes.GetProperty("pageCount").GetInt32());
            Assert.Equal(2, notes.GetProperty("page").GetInt32());
            Assert.Equal(3, notes.GetProperty("items").GetArrayLength());
            var history = activity.GetProperty("history");
            Assert.Equal(history.GetProperty("pageCount").GetInt32(), history.GetProperty("page").GetInt32());
            Assert.True(history.GetProperty("items").GetArrayLength() > 0);
        }

        // A closed Case, and an archived one, offer none of these and take none.
        var database = await factory.DatabaseAsync;
        await database.ExecuteAsync(
            $"UPDATE CaseWorkflows SET State = '{nameof(CaseLifecycleState.PrincipalCancelled)}' WHERE CaseId = '{caseId:D}'");
        foreach (var archive in new[] { false, true })
        {
            if (archive)
            {
                // Archived by the signed-in member of staff with their one role, as the frame reads an archive.
                var archivedByRoles = JsonSerializer.Serialize(new[] { StaffRole.Engineer });
                await database.ExecuteAsync(
                    $"UPDATE CaseWorkflows SET ArchivedAtUtc = SYSDATETIMEOFFSET(), ArchivedByKind = N'Staff', ArchivedBySubjectId = N'{staffId:D}', ArchivedByRolesJson = N'{archivedByRoles}', ArchiveReason = N'Test archive' WHERE CaseId = '{caseId:D}'");
            }

            using (var read = await PostMcpAsync(desktop, token, ToolCallPayload(++rpc, "pegasus_case_activity_get", new { caseId })))
            {
                var activity = await ReadStructuredContentAsync(read);
                Assert.False(activity.GetProperty("canManageAlerts").GetBoolean());
                Assert.False(activity.GetProperty("canAcknowledgeAlerts").GetBoolean());
                Assert.False(activity.GetProperty("canPinNotes").GetBoolean());
                Assert.Empty(activity.GetProperty("activeAlerts").EnumerateArray());
            }

            using (var refused = await PostMcpAsync(desktop, token, ToolCallPayload(++rpc, "pegasus_case_activity_action", new
            {
                caseId, operationKey = archive ? "mcp:activity-archived" : "mcp:activity-closed", action = "raise_alert", text = "Too late."
            })))
            {
                _ = await RefusalAsync(refused);
            }
        }
    }

    /// <summary>
    /// The Automation Actor takes the seven acts and pins a note as it is added (operator, 21 December 2026:
    /// "Allow the Automation Actor"), under its own identity. Its acknowledgement counts for itself alone
    /// (operator: "Itself alone, migration approved (Recommended)"): its own acknowledgedByYou is true,
    /// and the staff count does not move.
    /// </summary>
    [Fact]
    public async Task TheAutomationActorTakesTheSevenActsAndPinsANoteAsItIsAddedUnderItsOwnIdentity()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var rpc = 0;

        Guid noteId;
        using (var noted = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_case_note_add", new
        {
            caseId, operationKey = "mcp:activity-actor-note", note = "Noted by the Actor."
        })))
        {
            noteId = (await ReadStructuredContentAsync(noted)).GetProperty("noteId").GetGuid();
            Assert.NotEqual(Guid.Empty, noteId);
        }

        async Task<JsonElement> ReadActivityAsync()
        {
            using var read = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_case_activity_get", new { caseId }));
            return (await ReadStructuredContentAsync(read)).Clone();
        }

        async Task<JsonElement> ActAsync(string key, string action, params (string Key, object? Value)[] inputs)
        {
            using var response = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_case_activity_action", Act(caseId, key, action, inputs)));
            var answered = (await ReadStructuredContentAsync(response)).Clone();
            Assert.Equal(action, answered.GetProperty("action").GetString());
            return answered;
        }

        var activity = await ReadActivityAsync();
        Assert.True(activity.GetProperty("canManageAlerts").GetBoolean());
        Assert.True(activity.GetProperty("canAcknowledgeAlerts").GetBoolean());
        Assert.True(activity.GetProperty("canPinNotes").GetBoolean());
        Assert.Contains(
            activity.GetProperty("notes").GetProperty("items").EnumerateArray(),
            entry => entry.GetProperty("text").GetString() == "Noted by the Actor."
                && entry.GetProperty("viaConnector").GetBoolean() == false
                && entry.GetProperty("actorKind").GetString() == nameof(ActorKind.Automation)
                && !entry.GetProperty("pinned").GetBoolean());
        Assert.Empty(activity.GetProperty("activeAlerts").EnumerateArray());

        // Urgency: marked at the Case's version, cleared at the next.
        await ActAsync("mcp:activity-actor-mark", "mark_urgent", ("expectedVersion", activity.GetProperty("caseVersion").GetInt64()));
        activity = await ReadActivityAsync();
        Assert.True(activity.GetProperty("isUrgent").GetBoolean());
        await ActAsync("mcp:activity-actor-clear", "clear_urgent", ("expectedVersion", activity.GetProperty("caseVersion").GetInt64()));
        Assert.False((await ReadActivityAsync()).GetProperty("isUrgent").GetBoolean());

        // An alert raised by the Automation Actor names it, is owed to every person and is its own to acknowledge.
        var raised = await ActAsync("mcp:activity-actor-raise", "raise_alert", ("text", "Ring the garage first."));
        var alertId = raised.GetProperty("alertId").GetGuid();
        activity = await ReadActivityAsync();
        var alert = Assert.Single(activity.GetProperty("activeAlerts").EnumerateArray());
        Assert.Equal(alertId, alert.GetProperty("alertId").GetGuid());
        Assert.Equal(ActorDisplayNames.Automation, alert.GetProperty("raisedBy").GetString());
        Assert.False(alert.GetProperty("acknowledgedByYou").GetBoolean());
        await ActAsync("mcp:activity-actor-acknowledge", "acknowledge_alert", ("alertId", alertId));
        await ActAsync("mcp:activity-actor-acknowledge-again", "acknowledge_alert", ("alertId", alertId));
        alert = Assert.Single((await ReadActivityAsync()).GetProperty("activeAlerts").EnumerateArray());
        Assert.True(alert.GetProperty("acknowledgedByYou").GetBoolean());
        Assert.Equal(0, alert.GetProperty("acknowledgedBy").GetInt32());

        // A later session of the same client reads the same acknowledgement.
        var anotherSession = await RequestTokenAsync(client, AllScopes);
        using (var again = await PostMcpAsync(client, anotherSession, ToolCallPayload(++rpc, "pegasus_case_activity_get", new { caseId })))
        {
            var other = await ReadStructuredContentAsync(again);
            Assert.True(Assert.Single(other.GetProperty("activeAlerts").EnumerateArray()).GetProperty("acknowledgedByYou").GetBoolean());
        }

        await ActAsync("mcp:activity-actor-cancel", "cancel_alert", ("alertId", alertId));
        activity = await ReadActivityAsync();
        Assert.Empty(activity.GetProperty("activeAlerts").EnumerateArray());
        var past = Assert.Single(activity.GetProperty("pastAlerts").EnumerateArray());
        Assert.Equal(ActorDisplayNames.Automation, past.GetProperty("cancelledBy").GetString());

        // Pin and unpin an existing note, and pin a note as it is added.
        await ActAsync("mcp:activity-actor-pin", "pin_note", ("noteId", noteId));
        Assert.True(PinnedOf(await ReadActivityAsync(), "Noted by the Actor."));
        await ActAsync("mcp:activity-actor-unpin", "unpin_note", ("noteId", noteId));
        Assert.False(PinnedOf(await ReadActivityAsync(), "Noted by the Actor."));
        using (var pinned = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_case_note_add", new
        {
            caseId, operationKey = "mcp:activity-actor-pin-on-add", note = "Pin me.", pin = true
        })))
        {
            _ = await ReadStructuredContentAsync(pinned);
        }

        Assert.True(PinnedOf(await ReadActivityAsync(), "Pin me."));

        await using var scope = mcpFactory.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        var alertRow = await db.CaseAlerts.AsNoTracking().SingleAsync(row => row.CaseId == caseId);
        Assert.Equal(nameof(ActorKind.Automation), alertRow.RaisedByActorKind);
        Assert.Equal(nameof(ActorKind.Automation), alertRow.CancelledByActorKind);
        Assert.Equal(1, await db.CaseAlertAcknowledgements.AsNoTracking()
            .CountAsync(row => row.AlertId == alertId && row.ActorKind == nameof(ActorKind.Automation)));
        Assert.Equal(nameof(ActorKind.Automation), (await db.CaseNotePins.AsNoTracking().SingleAsync(row => row.CaseId == caseId)).PinnedByActorKind);

        static bool PinnedOf(JsonElement activity, string text) =>
            activity.GetProperty("notes").GetProperty("items").EnumerateArray()
                .Single(entry => entry.GetProperty("text").GetString() == text).GetProperty("pinned").GetBoolean();
    }

    /// <summary>Casework scope still gates the acts: a token without automation.cases takes none.</summary>
    [Fact]
    public async Task ATokenWithoutTheCasesScopeTakesNoCaseActivityAct()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var intakeOnly = await RequestTokenAsync(client, "automation.intake");

        using var refused = await PostMcpAsync(client, intakeOnly, ToolCallPayload(1, "pegasus_case_activity_action",
            Act(caseId, "mcp:activity-actor-no-scope", "raise_alert", ("text", "x"))));
        await AssertScopeDeniedAsync(refused, "automation.cases");
        await using var scope = mcpFactory.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        Assert.Equal(0, await db.CaseAlerts.AsNoTracking().CountAsync(row => row.CaseId == caseId));
    }

    /// <summary>
    /// A refused call's own words, decoded: the raw JSON escapes an apostrophe.
    /// </summary>
    private static async Task<string> RefusalAsync(HttpResponseMessage response)
    {
        using var document = await ReadJsonRpcAsync(response);
        var result = document.RootElement.GetProperty("result");
        Assert.True(
            result.TryGetProperty("isError", out var isError) && isError.GetBoolean(),
            "Expected a refused tool call: " + result);
        return string.Join(
            ' ',
            result.GetProperty("content").EnumerateArray()
                .Select(block => block.TryGetProperty("text", out var text) ? text.GetString() : null)
                .OfType<string>());
    }

    [Fact]
    public async Task AMergedRecordsNoteIsListedWithTheRecordThatOwnsItAndCannotBePinned()
    {
        var (factory, services, detail) = await ImageIntakePersistenceTests.RegisteredRecordAsync("activity-inherited");
        using var host = WithDesktopSignIn(factory);
        using var desktop = CreateConnector(host);
        var (_, staffToken) = await SignedInStaffAsync(host, desktop, "desktop-inherited", StaffRole.Engineer);
        var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
        var writtenAt = new DateTimeOffset(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
        var instruction = await services.GetRequiredService<ICreateManualCase>().ExecuteAsync(
            new(actor, "case-for-activity", "QDOS", CaseType.Inspection,
                new(VehicleRegistration: "XY34ZZZ", ClaimantName: "Activity Claimant", ClaimNumber: "ACT-41")),
            CancellationToken.None);
        var caseId = instruction.CaseId;
        var notes = services.GetRequiredService<IIntakeRecordTimelineStore>();
        var images = IntakeRecord.VehicleImages(detail.Record.Id);
        await notes.AddAsync(new(images, actor, "on-images", "Photographs supplied by the garage."), writtenAt, CancellationToken.None);
        var onImages = Assert.Single((await notes.ListNotesAsync(images, 1, CancellationToken.None)).Items);
        var sourceItem = await services.GetRequiredService<IUnidentifiedStore>()
            .GetByOriginAsync(UnidentifiedOrigin.Receipt(detail.Record.Origin.ReceiptId), CancellationToken.None);
        Assert.NotNull(sourceItem);
        var item = IntakeRecord.Unidentified(sourceItem.Id);
        await notes.AddAsync(new(item, actor, "on-item", "The garage supplied the claim number."), writtenAt, CancellationToken.None);
        var onItem = Assert.Single((await notes.ListNotesAsync(item, 1, CancellationToken.None)).Items);
        var lease = await ImageIntakePersistenceTests.ClaimLeaseAsync(services, caseId, actor, "link-for-activity");
        var receipt = await services.GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(detail.Record.Origin.ReceiptId, CancellationToken.None);
        await services.GetRequiredService<ILinkIntake>().ExecuteAsync(
            new(receipt!.Id, caseId, receipt.Version, lease.Version, lease.Token, actor, "link",
                "Staff confirmed the photographs belong with this instruction."),
            CancellationToken.None);

        var rpc = 0;
        Guid onImagesId;
        Guid onItemId;
        using (var read = await PostMcpAsync(desktop, staffToken, ToolCallPayload(++rpc, "pegasus_case_activity_get", new { caseId })))
        {
            var activity = await ReadStructuredContentAsync(read);
            var entries = activity.GetProperty("notes").GetProperty("items").EnumerateArray().ToArray();
            var fromImages = Assert.Single(entries, entry => entry.GetProperty("text").GetString() == "Photographs supplied by the garage.");
            onImagesId = fromImages.GetProperty("entryId").GetGuid();
            Assert.Equal(onImages.EntryId, onImagesId);
            Assert.Equal(detail.Record.Id, fromImages.GetProperty("sourceImageIntakeId").GetGuid());
            Assert.Equal(detail.Record.ImageIntakeReference, fromImages.GetProperty("sourceReference").GetString());
            Assert.Equal(JsonValueKind.Null, fromImages.GetProperty("sourceUnidentifiedItemId").ValueKind);
            var fromItem = Assert.Single(entries, entry => entry.GetProperty("text").GetString() == "The garage supplied the claim number.");
            onItemId = fromItem.GetProperty("entryId").GetGuid();
            Assert.Equal(onItem.EntryId, onItemId);
            Assert.Equal(sourceItem.Id, fromItem.GetProperty("sourceUnidentifiedItemId").GetGuid());
            Assert.Equal(sourceItem.Reference, fromItem.GetProperty("sourceReference").GetString());
            Assert.Equal(JsonValueKind.Null, fromItem.GetProperty("sourceImageIntakeId").ValueKind);
        }

        // Only a note of the Case itself can be pinned.
        foreach (var (operationKey, noteId) in new[] { ("mcp:activity-pin-images", onImagesId), ("mcp:activity-pin-item", onItemId) })
        {
            using var refused = await PostMcpAsync(desktop, staffToken, ToolCallPayload(++rpc, "pegasus_case_activity_action",
                Act(caseId, operationKey, "pin_note", ("noteId", noteId))));
            Assert.Contains("was not found", await RefusalAsync(refused), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AMailQuerysSubjectIsGivenOnlyToACallerHoldingMail()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        var messageId = await AutomationSendIngressTests.SeedRetainedMessageAsync(
            mcpFactory, "mcp-activity-query", "activity-query@collisionengineers.example");
        await AutomationSendIngressTests.OpenQueryOnMessageAsync(mcpFactory, caseId, messageId);
        using var client = mcpFactory.CreateClient();
        var casesOnly = await RequestTokenAsync(client, "automation.cases");
        var casesAndMail = await RequestTokenAsync(client, "automation.cases automation.mail");

        // The query names its message to both callers; its subject only to the one holding Mail.
        using (var read = await PostMcpAsync(client, casesOnly, ToolCallPayload(1, "pegasus_case_activity_get", new { caseId })))
        {
            var query = Assert.Single((await ReadStructuredContentAsync(read)).GetProperty("queries").EnumerateArray());
            Assert.Equal(messageId, query.GetProperty("retainedMessageId").GetGuid());
            Assert.Equal(JsonValueKind.Null, query.GetProperty("messageSubject").ValueKind);
        }

        using (var read = await PostMcpAsync(client, casesAndMail, ToolCallPayload(2, "pegasus_case_activity_get", new { caseId })))
        {
            var query = Assert.Single((await ReadStructuredContentAsync(read)).GetProperty("queries").EnumerateArray());
            Assert.Equal(messageId, query.GetProperty("retainedMessageId").GetGuid());
            Assert.Equal("The labour rate", query.GetProperty("messageSubject").GetString());
        }
    }

    /// <summary>The arguments of one pegasus_case_activity_action call, with the inputs it names.</summary>
    private static Dictionary<string, object?> Act(
        Guid caseId,
        string operationKey,
        string action,
        params (string Key, object? Value)[] inputs)
    {
        var arguments = new Dictionary<string, object?>
        {
            ["caseId"] = caseId,
            ["operationKey"] = operationKey,
            ["action"] = action
        };
        foreach (var (key, value) in inputs)
        {
            arguments[key] = value;
        }

        return arguments;
    }
}
