using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Identity;
using Pegasus.Core.Workflow;
using Pegasus.Web.Mcp;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// MCP-03 caller evidence for the two intake writes the tranche rule had not
/// yet seen a real caller for: a source submitted on the automation channel,
/// and an Unidentified item resolved through the same Core command as staff.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class AutomationIntakeSubmitIngressTests
{
    [Fact]
    public async Task SubmittedSourceIsQueuedProcessedListedAndResolvedThroughMcp()
    {
        using var factory = new IntakeWebApplicationFactory("Development", true);
        using var mcpFactory = WithAutomationMcp(factory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, "automation.intake");
        // Only images become Unidentified (operator, 13 October 2026): an
        // image that cannot be read is held there for a staff decision.
        var content = "not a JPEG"u8.ToArray();
        const string receiptToken = "network-drive:scan-0001";

        Guid stagedReceiptId;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_intake_submit", new
        {
            fileName = "scan-0001.jpg",
            mediaType = "image/jpeg",
            contentBase64 = Convert.ToBase64String(content),
            externalReceiptToken = receiptToken,
            operationKey = "mcp:intake-submit-1"
        })))
        {
            var submitted = await ReadStructuredContentAsync(response);
            Assert.False(submitted.GetProperty("isDuplicate").GetBoolean());
            stagedReceiptId = submitted.GetProperty("receiptId").GetGuid();
        }

        // The same token with the same bytes is the same submission.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_intake_submit", new
        {
            fileName = "scan-0001.jpg",
            mediaType = "image/jpeg",
            contentBase64 = Convert.ToBase64String(content),
            externalReceiptToken = receiptToken,
            operationKey = "mcp:intake-submit-2"
        })))
        {
            Assert.True((await ReadStructuredContentAsync(response)).GetProperty("isDuplicate").GetBoolean());
        }

        // Different bytes under the same token fail closed.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_intake_submit", new
        {
            fileName = "scan-0001.jpg",
            mediaType = "image/jpeg",
            contentBase64 = Convert.ToBase64String("different bytes"u8.ToArray()),
            externalReceiptToken = receiptToken,
            operationKey = "mcp:intake-submit-3"
        })))
        {
            _ = await ReadErrorTextAsync(response);
        }

        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM ActionHistory
            WHERE ActorKind = N'Automation'
              AND EventKind = N'pegasus_intake_submit'
              AND Outcome = N'Failed'
            """));

        // The Worker's processing, run in-process as the Worker would run it.
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            _ = await IntakeWebDriver.DrainStagedAsync(scope.ServiceProvider, stagedReceiptId);
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_intake_queue_list", new { })))
        {
            var queue = await ReadStructuredContentAsync(response);
            Assert.NotEmpty(queue.GetProperty("items").EnumerateArray());
        }

        string reference;
        long version;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_unidentified_list", new { })))
        {
            var list = await ReadStructuredContentAsync(response);
            reference = Assert.Single(list.GetProperty("items").EnumerateArray()).GetProperty("reference").GetString()!;
        }
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(6, "pegasus_unidentified_get", new { reference })))
        {
            var detail = await ReadStructuredContentAsync(response);
            version = detail.GetProperty("item").GetProperty("version").GetInt64();
            Assert.Equal("Open", detail.GetProperty("item").GetProperty("state").GetString());
        }

        var originalVersion = version;

        // A stale version is refused before anything moves.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(7, "pegasus_unidentified_resolve", new
        {
            reference,
            expectedVersion = version + 5,
            reason = "Not ours.",
            targetKind = "Closed",
            operationKey = "mcp:unidentified-resolve-stale"
        })))
        {
            _ = await ReadErrorTextAsync(response);
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(8, "pegasus_unidentified_resolve", new
        {
            reference,
            expectedVersion = version,
            reason = "Not ours.",
            targetKind = "Closed",
            operationKey = "mcp:unidentified-resolve"
        })))
        {
            var resolved = await ReadStructuredContentAsync(response);
            Assert.NotEqual("Open", resolved.GetProperty("state").GetString());
            Assert.True(resolved.GetProperty("version").GetInt64() > version);
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(9, "pegasus_unidentified_list", new { })))
        {
            var list = await ReadStructuredContentAsync(response);
            Assert.Empty(list.GetProperty("items").EnumerateArray());
        }

        // Reopen and Close with reason are the staff acts too.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(10, "pegasus_unidentified_get", new { reference })))
        {
            version = (await ReadStructuredContentAsync(response)).GetProperty("item").GetProperty("version").GetInt64();
        }
        var resolvedVersion = version;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(11, "pegasus_unidentified_reopen", new
        {
            reference,
            expectedVersion = version,
            reason = "The close was the wrong call.",
            operationKey = "mcp:unidentified-reopen"
        })))
        {
            var reopened = await ReadStructuredContentAsync(response);
            Assert.Equal("Open", reopened.GetProperty("state").GetString());
            version = reopened.GetProperty("version").GetInt64();
        }

        // The destinations that only recorded an outcome are gone. The whole
        // former payload, targetId included, is refused with the one sentence,
        // and so is a number or a list of names; the item stays open.
        var refusedKinds = new[]
        {
            "InstructionCase", "ImageIntake", "Triage", "ExternalReference", "0", "3", "Closed, Closed"
        };
        var refusedCall = 20;
        foreach (var refused in refusedKinds)
        {
            using var response = await PostMcpAsync(client, token, ToolCallPayload(refusedCall++, "pegasus_unidentified_resolve", new
            {
                reference,
                expectedVersion = version,
                reason = "Belongs to an external file.",
                targetKind = refused,
                targetId = "External file 42",
                targetReference = (string?)null,
                operationKey = "mcp:unidentified-resolve-" + refusedCall
            }));
            Assert.Contains(
                "The Unidentified resolution is not recognized: Closed.",
                await ReadErrorTextAsync(response),
                StringComparison.Ordinal);
        }
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(refusedCall++, "pegasus_unidentified_get", new { reference })))
        {
            var unchanged = (await ReadStructuredContentAsync(response)).GetProperty("item");
            Assert.Equal("Open", unchanged.GetProperty("state").GetString());
            Assert.Equal(version, unchanged.GetProperty("version").GetInt64());
        }
        using (var toolsResponse = await PostMcpAsync(client, token, ToolsListPayload(refusedCall)))
        {
            using var tools = await ReadJsonRpcAsync(toolsResponse);
            var resolveTool = tools.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
                .Single(tool => tool.GetProperty("name").GetString() == "pegasus_unidentified_resolve");
            var properties = resolveTool.GetProperty("inputSchema").GetProperty("properties");
            Assert.True(properties.TryGetProperty("targetKind", out _));
            Assert.False(properties.TryGetProperty("targetId", out _));
            Assert.False(properties.TryGetProperty("targetReference", out _));
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(13, "pegasus_unidentified_resolve", new
        {
            reference,
            expectedVersion = version,
            reason = "Not ours.",
            targetKind = "Closed",
            operationKey = "mcp:unidentified-close"
        })))
        {
            var closed = await ReadStructuredContentAsync(response);
            Assert.NotEqual("Open", closed.GetProperty("state").GetString());
        }

        // The Closed list is the Cases page's Closed filter: the item, with its reason, and no continuation.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(14, "pegasus_unidentified_list", new { state = "Closed" })))
        {
            var list = await ReadStructuredContentAsync(response);
            var closedItem = Assert.Single(list.GetProperty("items").EnumerateArray());
            Assert.Equal(reference, closedItem.GetProperty("reference").GetString());
            Assert.Equal("Not ours.", closedItem.GetProperty("closedReason").GetString());
        }
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(15, "pegasus_unidentified_list", new { })))
        {
            Assert.Empty((await ReadStructuredContentAsync(response)).GetProperty("items").EnumerateArray());
        }
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(17, "pegasus_unidentified_list", new { state = "Closed", cursor = "x" })))
        {
            Assert.Contains("no continuation", await ReadErrorTextAsync(response), StringComparison.Ordinal);
        }
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(18, "pegasus_unidentified_list", new { state = "Closed", limit = 101 })))
        {
            _ = await ReadErrorTextAsync(response);
        }
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(19, "pegasus_unidentified_list", new { state = "Closed", limit = 1 })))
        {
            var page = await ReadStructuredContentAsync(response);
            Assert.Equal(1, page.GetProperty("limit").GetInt32());
            Assert.Single(page.GetProperty("items").EnumerateArray());
            Assert.True(
                !page.TryGetProperty("nextCursor", out var next) || next.ValueKind == JsonValueKind.Null);
        }
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(16, "pegasus_unidentified_list", new { state = "Resolved" })))
        {
            Assert.Contains("Open or Closed", await ReadErrorTextAsync(response), StringComparison.Ordinal);
        }

        Assert.Equal(2, await (await factory.DatabaseAsync).ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM ActionHistory
            WHERE ActorKind = N'Automation'
              AND EventKind = N'pegasus_unidentified_resolve'
              AND Outcome = N'Succeeded'
            """));
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM ActionHistory
            WHERE ActorKind = N'Automation'
              AND EventKind = N'pegasus_unidentified_reopen'
              AND Outcome = N'Succeeded'
            """));

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(90, "pegasus_unidentified_resolve", new
        {
            reference, expectedVersion = originalVersion, reason = "Not ours.", targetKind = "Closed",
            operationKey = "mcp:unidentified-resolve"
        })))
        {
            var replay = await ReadStructuredContentAsync(response);
            Assert.True(replay.GetProperty("isReplay").GetBoolean());
            Assert.NotEqual("Open", replay.GetProperty("state").GetString());
        }
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(91, "pegasus_unidentified_resolve", new
        {
            reference, expectedVersion = originalVersion + 1, reason = "Not ours.", targetKind = "Closed",
            operationKey = "mcp:unidentified-resolve"
        })))
        {
            _ = await ReadErrorTextAsync(response);
        }
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(92, "pegasus_unidentified_reopen", new
        {
            reference, expectedVersion = resolvedVersion, reason = "The close was the wrong call.",
            operationKey = "mcp:unidentified-reopen"
        })))
        {
            var replay = await ReadStructuredContentAsync(response);
            Assert.True(replay.GetProperty("isReplay").GetBoolean());
            Assert.Equal("Open", replay.GetProperty("state").GetString());
            Assert.Equal(resolvedVersion + 1, replay.GetProperty("version").GetInt64());
        }
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(93, "pegasus_unidentified_reopen", new
        {
            reference, expectedVersion = resolvedVersion + 1, reason = "The close was the wrong call.",
            operationKey = "mcp:unidentified-reopen"
        })))
        {
            _ = await ReadErrorTextAsync(response);
        }
    }

    /// <summary>
    /// Link to Case on an Unidentified item is the staff act: the Automation
    /// Actor reads the destinations the record's dialog offers and links through
    /// the same Core command, under a lease held for that one command, which
    /// resolves the item.
    /// </summary>
    [Fact]
    public async Task TheActorLinksAnUnidentifiedItemToACaseThroughTheStaffCommand()
    {
        using var factory = new IntakeWebApplicationFactory();
        var (originReceiptId, _, _) = await UnidentifiedRecordWebTests.SeedOpenItemAsync(
            factory, Pegasus.Core.Intake.Unidentified.UnidentifiedReasonCode.UnreadableOrCorruptContent);
        var (otherOriginReceiptId, _, _) = await UnidentifiedRecordWebTests.SeedOpenItemAsync(
            factory, Pegasus.Core.Intake.Unidentified.UnidentifiedReasonCode.UnreadableOrCorruptContent);
        var (receiptId, _, reference) = await UnidentifiedRecordWebTests.SeedOpenItemAsync(
            factory, Pegasus.Core.Intake.Unidentified.UnidentifiedReasonCode.UnreadableOrCorruptContent);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await ImageIntakeTestData.SeedCaseAsync(
            mcpFactory.Services,
            originReceiptId,
            "LINK42001",
            nameof(Pegasus.Core.Workflow.CaseLifecycleState.Review));
        var otherCaseId = await ImageIntakeTestData.SeedCaseAsync(
            mcpFactory.Services,
            otherOriginReceiptId,
            "LINK42002",
            nameof(Pegasus.Core.Workflow.CaseLifecycleState.Review));
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);

        long receiptVersion;
        long caseVersion;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_unidentified_get", new
        {
            reference,
            caseQuery = "LINK42001"
        })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.True(detail.GetProperty("canLinkCase").GetBoolean());
            receiptVersion = detail.GetProperty("receiptVersion").GetInt64();
            var destination = Assert.Single(detail.GetProperty("linkDestinations").EnumerateArray());
            Assert.Equal(caseId, destination.GetProperty("caseId").GetGuid());
            Assert.False(destination.GetProperty("isTriageCase").GetBoolean());
            caseVersion = destination.GetProperty("version").GetInt64();
        }

        // A stale received-file version is refused with the reload guidance and nothing is linked.
        using (var stale = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_unidentified_action", new
        {
            reference,
            action = "link_case",
            operationKey = "mcp:unidentified-link-stale",
            caseId,
            expectedReceiptVersion = receiptVersion + 1,
            expectedCaseVersion = caseVersion
        })))
        {
            Assert.Contains(
                "reload it with pegasus_unidentified_get",
                await ReadErrorTextAsync(stale),
                StringComparison.Ordinal);
        }
        Assert.Equal(0, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"SELECT COUNT(*) FROM IntakeManualAssociations WHERE IntakeReceiptId = '{receiptId}' AND IsActive = 1"));

        // A link without the Case's version is refused before anything is held.
        using (var missing = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_unidentified_action", new
        {
            reference,
            action = "link_case",
            operationKey = "mcp:unidentified-link-missing",
            caseId,
            expectedReceiptVersion = receiptVersion
        })))
        {
            Assert.Contains("expectedCaseVersion", await ReadErrorTextAsync(missing), StringComparison.Ordinal);
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_unidentified_action", new
        {
            reference,
            action = "link_case",
            operationKey = "mcp:unidentified-link-1",
            caseId,
            expectedReceiptVersion = receiptVersion,
            expectedCaseVersion = caseVersion
        })))
        {
            var linked = await ReadStructuredContentAsync(response);
            Assert.Equal("link_case", linked.GetProperty("action").GetString());
            Assert.Equal(caseId, linked.GetProperty("linkedCaseId").GetGuid());
            Assert.Equal("LINK42001", linked.GetProperty("linkedCaseReference").GetString());
            Assert.NotEqual("Open", linked.GetProperty("item").GetProperty("state").GetString());
        }
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"SELECT COUNT(*) FROM IntakeManualAssociations WHERE IntakeReceiptId = '{receiptId}' AND IsActive = 1 AND CaseId = '{caseId}'"));

        // The same key repeating the link answers what was recorded, though the receipt, the Case and
        // the item have all moved on and the call presents no lease token.
        using (var replay = await PostMcpAsync(client, token, ToolCallPayload(7, "pegasus_unidentified_action", new
        {
            reference,
            action = "link_case",
            operationKey = "mcp:unidentified-link-1",
            caseId,
            expectedReceiptVersion = receiptVersion,
            expectedCaseVersion = caseVersion
        })))
        {
            var replayed = await ReadStructuredContentAsync(replay);
            Assert.True(replayed.GetProperty("isReplay").GetBoolean());
            Assert.Equal(caseId, replayed.GetProperty("linkedCaseId").GetGuid());
        }
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"SELECT COUNT(*) FROM IntakeMutationHistory WHERE IntakeReceiptId = '{receiptId}' AND EventType = N'intake_case_linked' AND Reason = N'Linked from {reference}.'"));
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"SELECT COUNT(*) FROM IntakeMutationHistory WHERE IntakeReceiptId = '{receiptId}' AND EventType = N'intake_case_linked'"));

        // The same key aimed at another Case is a different request and is refused, not replayed.
        using (var changed = await PostMcpAsync(client, token, ToolCallPayload(8, "pegasus_unidentified_action", new
        {
            reference,
            action = "link_case",
            operationKey = "mcp:unidentified-link-1",
            caseId = otherCaseId,
            expectedReceiptVersion = receiptVersion,
            expectedCaseVersion = caseVersion
        })))
        {
            Assert.Contains(
                "The operation key was already used with different details.",
                await ReadErrorTextAsync(changed),
                StringComparison.Ordinal);
        }
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"SELECT COUNT(*) FROM IntakeMutationHistory WHERE OperationKey = N'mcp:unidentified-link-1'"));

        // A key whose letters differ only in case is another request, not the recorded one.
        using (var recased = await PostMcpAsync(client, token, ToolCallPayload(9, "pegasus_unidentified_action", new
        {
            reference,
            action = "link_case",
            operationKey = "mcp:Unidentified-Link-1",
            caseId,
            expectedReceiptVersion = receiptVersion,
            expectedCaseVersion = caseVersion
        })))
        {
            Assert.Contains(
                "The operation key was already used with different details.",
                await ReadErrorTextAsync(recased),
                StringComparison.Ordinal);
        }

        // The item is resolved, so the record no longer offers Link to Case and a second link is refused.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_unidentified_get", new { reference })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.False(detail.GetProperty("canLinkCase").GetBoolean());
            Assert.Empty(detail.GetProperty("linkDestinations").EnumerateArray());
        }
        using (var again = await PostMcpAsync(client, token, ToolCallPayload(6, "pegasus_unidentified_action", new
        {
            reference,
            action = "link_case",
            operationKey = "mcp:unidentified-link-2",
            caseId,
            expectedReceiptVersion = receiptVersion + 1,
            expectedCaseVersion = caseVersion
        })))
        {
            Assert.Contains("not offered", await ReadErrorTextAsync(again), StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// link_case takes a presented edit lease token, and a Case version ahead of
    /// the record's claims nothing and links nothing (#2990).
    /// </summary>
    [Fact]
    public async Task LinkCaseRefusesACaseVersionAheadOfTheRecordsAndTakesAPresentedLeaseToken()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var mcpFactory = WithAutomationMcp(factory);
        var item = await SeedLinkableItemAsync(factory, mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var (receiptVersion, caseVersion) = await ReadLinkVersionsAsync(client, token, item.Reference);

        using (var ahead = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_unidentified_action", new
        {
            reference = item.Reference,
            action = "link_case",
            operationKey = "mcp:unidentified-link-ahead",
            caseId = item.CaseId,
            expectedReceiptVersion = receiptVersion,
            expectedCaseVersion = caseVersion + 1
        })))
        {
            Assert.Contains("the case changed since it was read", await ReadErrorTextAsync(ahead), StringComparison.Ordinal);
        }

        string leaseToken;
        using (var begin = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_edit_begin", new
        {
            recordKind = "Case",
            recordId = item.CaseId,
            expectedVersion = caseVersion,
            operationKey = "mcp:unidentified-link-lease"
        })))
        {
            var lease = await ReadStructuredContentAsync(begin);
            leaseToken = lease.GetProperty("editLeaseToken").GetString()!;
            caseVersion = lease.GetProperty("version").GetInt64();
        }

        using var response = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_unidentified_action", new
        {
            reference = item.Reference,
            action = "link_case",
            operationKey = "mcp:unidentified-link-leased",
            caseId = item.CaseId,
            expectedReceiptVersion = receiptVersion,
            expectedCaseVersion = caseVersion,
            editLeaseToken = leaseToken
        }));
        Assert.Equal(item.CaseId, (await ReadStructuredContentAsync(response)).GetProperty("linkedCaseId").GetGuid());
    }

    [Fact]
    public async Task LinkCaseIsRefusedWhileAColleagueHoldsTheCase()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var mcpFactory = WithAutomationMcp(factory);
        var item = await SeedLinkableItemAsync(factory, mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var (receiptVersion, caseVersion) = await ReadLinkVersionsAsync(client, token, item.Reference);
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<CaseEditLeases>().ClaimAsync(
                new(item.CaseId, caseVersion, ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]), Guid.NewGuid().ToString("N")),
                CancellationToken.None);
        }

        using var response = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_unidentified_action", new
        {
            reference = item.Reference,
            action = "link_case",
            operationKey = "mcp:unidentified-link-held",
            caseId = item.CaseId,
            expectedReceiptVersion = receiptVersion,
            expectedCaseVersion = caseVersion
        }));

        Assert.Contains("case edit authority is already held", await ReadErrorTextAsync(response), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"SELECT COUNT(*) FROM IntakeManualAssociations WHERE IntakeReceiptId = '{item.ReceiptId}' AND IsActive = 1"));
    }

    /// <summary>An open Unidentified item and a Case in Review it can be linked to.</summary>
    private static async Task<(Guid ReceiptId, string Reference, Guid CaseId)> SeedLinkableItemAsync(
        IntakeWebApplicationFactory factory,
        WebApplicationFactory<Program> mcpFactory)
    {
        var (originReceiptId, _, _) = await UnidentifiedRecordWebTests.SeedOpenItemAsync(
            factory, Pegasus.Core.Intake.Unidentified.UnidentifiedReasonCode.UnreadableOrCorruptContent);
        var (receiptId, _, reference) = await UnidentifiedRecordWebTests.SeedOpenItemAsync(
            factory, Pegasus.Core.Intake.Unidentified.UnidentifiedReasonCode.UnreadableOrCorruptContent);
        var caseId = await ImageIntakeTestData.SeedCaseAsync(
            mcpFactory.Services, originReceiptId, "LINK42001", nameof(CaseLifecycleState.Review));
        return (receiptId, reference, caseId);
    }

    private static async Task<(long Receipt, long Case)> ReadLinkVersionsAsync(HttpClient client, string token, string reference)
    {
        using var response = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_unidentified_get", new
        {
            reference,
            caseQuery = "LINK42001"
        }));
        var detail = await ReadStructuredContentAsync(response);
        return (
            detail.GetProperty("receiptVersion").GetInt64(),
            Assert.Single(detail.GetProperty("linkDestinations").EnumerateArray()).GetProperty("version").GetInt64());
    }

    /// <summary>
    /// The item's source e-mail is found the way the record finds it: by the item's own message, and
    /// by the receipt's token when the mail was retained after the item was registered.
    /// </summary>
    [Fact]
    public async Task AnUnidentifiedItemNamesItsSourceEmailIncludingMailRetainedAfterRegistration()
    {
        using var factory = new IntakeWebApplicationFactory();
        var messageId = await UnidentifiedRecordWebTests.SeedSourceMessageAsync(factory, sendReady: false);
        var (_, itemId, reference) = await UnidentifiedRecordWebTests.SeedOpenItemAsync(
            factory, Pegasus.Core.Intake.Unidentified.UnidentifiedReasonCode.UnreadableOrCorruptContent,
            sourceMessageId: messageId);
        using var mcpFactory = WithAutomationMcp(factory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_unidentified_get", new { reference })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal(messageId, detail.GetProperty("sourceMessageId").GetGuid());
        }

        await using (var db = await (await factory.DatabaseAsync).CreateContextAsync())
        {
            // The mail was retained after the item was registered: the item holds no message of its own.
            await db.UnidentifiedItems.Where(item => item.Id == itemId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.SourceMessageId, (Guid?)null));
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_unidentified_get", new { reference })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal(messageId, detail.GetProperty("sourceMessageId").GetGuid());
        }
    }

    /// <summary>
    /// A Triage Case is a link destination too: its offer is labelled as one and carries the Triage
    /// version, and the link runs under its Triage edit scope.
    /// </summary>
    [Fact]
    public async Task TheActorLinksAnUnidentifiedItemToATriageCaseUnderItsEditScope()
    {
        using var factory = new IntakeWebApplicationFactory();
        var (receiptId, _, reference) = await UnidentifiedRecordWebTests.SeedOpenItemAsync(
            factory, Pegasus.Core.Intake.Unidentified.UnidentifiedReasonCode.UnreadableOrCorruptContent);
        using var mcpFactory = WithAutomationMcp(factory);
        var triageCaseId = await MailboxIntakeTestData.SeedTriageCaseAsync(mcpFactory.Services, null, "t.QDOS31950");
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);

        long receiptVersion;
        long triageVersion;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_unidentified_get", new
        {
            reference,
            caseQuery = "t.QDOS31950"
        })))
        {
            var detail = await ReadStructuredContentAsync(response);
            receiptVersion = detail.GetProperty("receiptVersion").GetInt64();
            var destination = Assert.Single(detail.GetProperty("linkDestinations").EnumerateArray());
            Assert.Equal(triageCaseId, destination.GetProperty("caseId").GetGuid());
            Assert.True(destination.GetProperty("isTriageCase").GetBoolean());
            triageVersion = destination.GetProperty("version").GetInt64();
        }

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_unidentified_action", new
        {
            reference,
            action = "link_case",
            operationKey = "mcp:unidentified-link-triage",
            caseId = triageCaseId,
            expectedReceiptVersion = receiptVersion,
            expectedCaseVersion = triageVersion
        })))
        {
            var linked = await ReadStructuredContentAsync(response);
            Assert.Equal(triageCaseId, linked.GetProperty("linkedCaseId").GetGuid());
            Assert.False(linked.GetProperty("isReplay").GetBoolean());
        }
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"SELECT COUNT(*) FROM IntakeManualAssociations WHERE IntakeReceiptId = '{receiptId}' AND IsActive = 1 AND CaseId = '{triageCaseId}'"));
    }

    /// <summary>
    /// A caller who searches Cases is told where Triage Cases, Unidentified items and Vehicle images
    /// are (#2866), and each list says which tool opens what it lists.
    /// </summary>
    [Fact]
    public async Task TheCaseToolsPointAtTheReceivedFilesListsAndEachListNamesItsGetter()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var mcpFactory = WithAutomationMcp(factory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);

        using var response = await PostMcpAsync(client, token, ToolsListPayload(1));
        using var document = await ReadJsonRpcAsync(response);
        var descriptions = document.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
            .ToDictionary(
                tool => tool.GetProperty("name").GetString()!,
                tool => tool.GetProperty("description").GetString()!);
        foreach (var caseTool in new[] { "pegasus_case_search", "pegasus_case_get" })
        {
            foreach (var named in new[] { "pegasus_triage_list", "pegasus_unidentified_list", "pegasus_image_intake_list" })
            {
                Assert.Contains(named, descriptions[caseTool], StringComparison.Ordinal);
            }
        }
        Assert.Contains("pegasus_triage_get", descriptions["pegasus_triage_list"], StringComparison.Ordinal);
        Assert.Contains("pegasus_unidentified_get", descriptions["pegasus_unidentified_list"], StringComparison.Ordinal);
        Assert.Contains("pegasus_image_intake_get", descriptions["pegasus_image_intake_list"], StringComparison.Ordinal);
        // A record can be associated with a Triage Case, which pegasus_case_get does not open.
        Assert.Contains("pegasus_triage_get", descriptions["pegasus_image_intake_list"], StringComparison.Ordinal);
        Assert.Contains("pegasus_case_get", descriptions["pegasus_image_intake_list"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task IntakeWritesEnforceTheIntakeScope()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        using var client = mcpFactory.CreateClient();
        var casesOnlyToken = await RequestTokenAsync(client, "automation.cases");

        var payloads = new[]
        {
            ToolCallPayload(1, "pegasus_intake_submit", new
            {
                fileName = "scan.pdf",
                mediaType = "application/pdf",
                contentBase64 = Convert.ToBase64String("x"u8.ToArray()),
                externalReceiptToken = "scope-probe",
                operationKey = "mcp:intake-submit-scope"
            }),
            ToolCallPayload(2, "pegasus_unidentified_resolve", new
            {
                reference = "U1",
                expectedVersion = 0,
                reason = "Scope probe.",
                targetKind = "Closed",
                operationKey = "mcp:unidentified-resolve-scope"
            }),
            ToolCallPayload(3, "pegasus_unidentified_reopen", new
            {
                reference = "U1",
                expectedVersion = 0,
                reason = "Scope probe.",
                operationKey = "mcp:unidentified-reopen-scope"
            })
        };
        foreach (var payload in payloads)
        {
            using var response = await PostMcpAsync(client, casesOnlyToken, payload);
            await AssertScopeDeniedAsync(response, AutomationMcp.IntakeScope);
        }
    }
}
