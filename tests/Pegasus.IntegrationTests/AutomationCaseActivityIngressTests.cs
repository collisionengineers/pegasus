using Pegasus.Core.Identity;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;
using static Pegasus.IntegrationTests.DesktopSignInTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Case activity through the Automation MCP (G2 of #2875): notes, history, queries and alerts
/// read back, and the acts that belong to a person taken by a member of staff and refused to the
/// Automation Actor.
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

        // A note pinned as it is added reads back pinned, among the Notes.
        using (var noted = await PostMcpAsync(desktop, token, ToolCallPayload(1, "pegasus_case_note_add", new
        {
            caseId, operationKey = "mcp:activity-note", note = "Parts ordered.", pin = true
        })))
        {
            Assert.Equal(caseId, (await ReadStructuredContentAsync(noted)).GetProperty("caseId").GetGuid());
        }

        Guid noteId;
        long version;
        using (var read = await PostMcpAsync(desktop, token, ToolCallPayload(2, "pegasus_case_activity_get", new { caseId })))
        {
            var activity = await ReadStructuredContentAsync(read);
            version = activity.GetProperty("caseVersion").GetInt64();
            Assert.False(activity.GetProperty("isUrgent").GetBoolean());
            Assert.True(activity.GetProperty("canPinNotes").GetBoolean());
            var note = Assert.Single(
                activity.GetProperty("notes").GetProperty("items").EnumerateArray(),
                entry => entry.GetProperty("text").GetString() == "Parts ordered.");
            Assert.True(note.GetProperty("pinned").GetBoolean());
            noteId = note.GetProperty("entryId").GetGuid();
        }

        using (var unpinned = await PostMcpAsync(desktop, token, ToolCallPayload(3, "pegasus_case_activity_action", new
        {
            caseId, operationKey = "mcp:activity-unpin", action = "unpin_note", noteId
        })))
        {
            Assert.Equal("unpin_note", (await ReadStructuredContentAsync(unpinned)).GetProperty("action").GetString());
        }

        using (var raised = await PostMcpAsync(desktop, token, ToolCallPayload(4, "pegasus_case_activity_action", new
        {
            caseId, operationKey = "mcp:activity-raise", action = "raise_alert", text = "Do not send before the garage rings."
        })))
        {
            _ = await ReadStructuredContentAsync(raised);
        }

        Guid alertId;
        using (var read = await PostMcpAsync(desktop, token, ToolCallPayload(5, "pegasus_case_activity_get", new { caseId })))
        {
            var activity = await ReadStructuredContentAsync(read);
            var note = Assert.Single(
                activity.GetProperty("notes").GetProperty("items").EnumerateArray(),
                entry => entry.GetProperty("text").GetString() == "Parts ordered.");
            Assert.False(note.GetProperty("pinned").GetBoolean());
            var alert = Assert.Single(activity.GetProperty("activeAlerts").EnumerateArray());
            Assert.Equal("Do not send before the garage rings.", alert.GetProperty("text").GetString());
            Assert.False(alert.GetProperty("acknowledgedByYou").GetBoolean());
            alertId = alert.GetProperty("alertId").GetGuid();
        }

        using (var acknowledged = await PostMcpAsync(desktop, token, ToolCallPayload(6, "pegasus_case_activity_action", new
        {
            caseId, operationKey = "mcp:activity-ack", action = "acknowledge_alert", alertId
        })))
        {
            _ = await ReadStructuredContentAsync(acknowledged);
        }

        using (var marked = await PostMcpAsync(desktop, token, ToolCallPayload(7, "pegasus_case_activity_action", new
        {
            caseId, operationKey = "mcp:activity-urgent", action = "mark_urgent", expectedVersion = version
        })))
        {
            _ = await ReadStructuredContentAsync(marked);
        }

        using (var cancelled = await PostMcpAsync(desktop, token, ToolCallPayload(8, "pegasus_case_activity_action", new
        {
            caseId, operationKey = "mcp:activity-cancel", action = "cancel_alert", alertId
        })))
        {
            _ = await ReadStructuredContentAsync(cancelled);
        }

        using (var read = await PostMcpAsync(desktop, token, ToolCallPayload(9, "pegasus_case_activity_get", new { caseId })))
        {
            var activity = await ReadStructuredContentAsync(read);
            Assert.True(activity.GetProperty("isUrgent").GetBoolean());
            Assert.Empty(activity.GetProperty("activeAlerts").EnumerateArray());
            var past = Assert.Single(activity.GetProperty("pastAlerts").EnumerateArray());
            Assert.True(past.GetProperty("acknowledgedByYou").GetBoolean());
            Assert.NotNull(past.GetProperty("cancelledBy").GetString());
        }

        Assert.NotEqual(Guid.Empty, staffId);
    }

    [Fact]
    public async Task TheAutomationActorReadsActivityAndIsRefusedTheActsThatBelongToAPerson()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);

        using (var noted = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_case_note_add", new
        {
            caseId, operationKey = "mcp:activity-actor-note", note = "Noted by the Actor."
        })))
        {
            _ = await ReadStructuredContentAsync(noted);
        }

        using (var read = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_case_activity_get", new { caseId })))
        {
            var activity = await ReadStructuredContentAsync(read);
            Assert.Contains(
                activity.GetProperty("notes").GetProperty("items").EnumerateArray(),
                entry => entry.GetProperty("text").GetString() == "Noted by the Actor.");
            Assert.Empty(activity.GetProperty("activeAlerts").EnumerateArray());
        }

        foreach (var (rpc, action) in new[] { (3, "raise_alert"), (4, "mark_urgent"), (5, "pin_note") })
        {
            using var refused = await PostMcpAsync(client, token, ToolCallPayload(rpc, "pegasus_case_activity_action", new
            {
                caseId, operationKey = $"mcp:activity-actor-{action}", action, text = "x", expectedVersion = 0, noteId = Guid.NewGuid()
            }));
            Assert.Contains("member of staff's", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        // A pin as a note is added is a person's too.
        using (var pinned = await PostMcpAsync(client, token, ToolCallPayload(6, "pegasus_case_note_add", new
        {
            caseId, operationKey = "mcp:activity-actor-pin", note = "Pin me.", pin = true
        })))
        {
            Assert.Contains("member of staff's", await ReadErrorTextAsync(pinned), StringComparison.Ordinal);
        }
    }
}
