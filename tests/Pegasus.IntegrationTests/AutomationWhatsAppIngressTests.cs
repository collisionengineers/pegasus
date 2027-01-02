using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.WhatsApp;
using Pegasus.Core.Identity;
using Pegasus.Core.Tasks;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Authentication;
using Pegasus.Web.Mcp;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The WhatsApp tools over real HTTP against the one server and LocalDB: the
/// scope each needs, the read-only marks, each read, the writes with their
/// operation-key replay, and the refusals. No tool here sends a message.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class AutomationWhatsAppIngressTests
{
    private const string ContactChat = "447700900301@s.whatsapp.net";
    private const string OtherChat = "447700900302@s.whatsapp.net";
    private static readonly DateTimeOffset At = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);

    private static readonly string[] WhatsAppTools =
    [
        "pegasus_classifier_run_record",
        "pegasus_rundown_get",
        "pegasus_rundown_record",
        "pegasus_whatsapp_chat_get",
        "pegasus_whatsapp_chat_list",
        "pegasus_whatsapp_chat_set_category",
        "pegasus_whatsapp_link_case",
        "pegasus_whatsapp_mark_no_case",
        "pegasus_whatsapp_media_download",
        "pegasus_whatsapp_message_list",
        "pegasus_whatsapp_message_window",
        "pegasus_whatsapp_reader_comparison",
        "pegasus_whatsapp_search",
        "pegasus_whatsapp_status",
        "pegasus_whatsapp_unlink_case"
    ];

    private static readonly string[] ReadTools =
    [
        "pegasus_rundown_get",
        "pegasus_whatsapp_chat_get",
        "pegasus_whatsapp_chat_list",
        "pegasus_whatsapp_media_download",
        "pegasus_whatsapp_message_list",
        "pegasus_whatsapp_message_window",
        "pegasus_whatsapp_reader_comparison",
        "pegasus_whatsapp_search",
        "pegasus_whatsapp_status"
    ];

    private const string ClassifierClientId = "test-whatsapp-classifier";
    private const string ClassifierClientSecret = "test-whatsapp-classifier-secret-0123456789";
    private static readonly string[] ClassifierTools =
    [
        "pegasus_case_get", "pegasus_case_search", "pegasus_classifier_run_record",
        "pegasus_whatsapp_chat_get", "pegasus_whatsapp_link_case", "pegasus_whatsapp_mark_no_case",
        "pegasus_whatsapp_media_download", "pegasus_whatsapp_message_list", "pegasus_whatsapp_message_window"
    ];

    [Fact]
    public async Task ClassifierCredentialListsOnlyItsToolsAndCannotBypassTheWriteGuards()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var automation = WithAutomationMcp(factory);
        using var classifier = automation.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("AutomationMcp:WhatsAppClassifierClientId", ClassifierClientId);
            builder.UseSetting("AutomationMcp:WhatsAppClassifierClientSecret", ClassifierClientSecret);
        });
        using var client = classifier.CreateClient();
        using var tokenResponse = await client.PostAsync("/connect/token", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = ClassifierClientId,
                ["client_secret"] = ClassifierClientSecret,
                ["scope"] = "automation.whatsapp automation.cases"
            }));
        var tokenBody = await tokenResponse.Content.ReadAsStringAsync();
        Assert.True(tokenResponse.IsSuccessStatusCode, tokenBody);
        using var tokenJson = JsonDocument.Parse(tokenBody);
        var token = tokenJson.RootElement.GetProperty("access_token").GetString()!;
        using var excessScope = await client.PostAsync("/connect/token", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = ClassifierClientId,
                ["client_secret"] = ClassifierClientSecret,
                ["scope"] = "automation.whatsapp automation.cases openid"
            }));
        Assert.False(excessScope.IsSuccessStatusCode);
        var ordinaryToken = await RequestTokenAsync(client, "automation.whatsapp automation.cases");
        using var ordinaryList = await PostMcpAsync(client, ordinaryToken, ToolsListPayload(11));
        using var ordinaryJson = await ReadJsonRpcAsync(ordinaryList);
        var ordinaryTools = ordinaryJson.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
            .Select(item => item.GetProperty("name").GetString()).ToArray();
        Assert.Contains("pegasus_whatsapp_status", ordinaryTools);
        Assert.Contains("pegasus_case_update_details", ordinaryTools);

        using var list = await PostMcpAsync(client, token, ToolsListPayload(1));
        using var listed = await ReadJsonRpcAsync(list);
        var tools = listed.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
            .Select(item => item.GetProperty("name").GetString()!).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(ClassifierTools, tools);
        using var allowedRead = await PostMcpAsync(client, token,
            ToolCallPayload(6, "pegasus_whatsapp_message_list", new { undecidedOnly = true }));
        _ = await ReadStructuredContentAsync(allowedRead);

        using var refusedSession = await PostMcpAsync(client, token, ToolCallPayload(7, "pegasus_session_get", new { }));
        Assert.Contains("authorization", await ReadErrorTextAsync(refusedSession), StringComparison.OrdinalIgnoreCase);
        using var refusedTool = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_whatsapp_status", new { }));
        Assert.Contains("authorization", await ReadErrorTextAsync(refusedTool), StringComparison.OrdinalIgnoreCase);
        // Setting a chat's category is not one of the classifier's tools.
        using var refusedCategory = await PostMcpAsync(client, token, ToolCallPayload(12, "pegasus_whatsapp_chat_set_category", new
        {
            chatId = Guid.NewGuid(), category = "Private", expectedVersion = 1, operationKey = "mcp:classifier-category"
        }));
        Assert.Contains("authorization", await ReadErrorTextAsync(refusedCategory), StringComparison.OrdinalIgnoreCase);
        var id = Guid.NewGuid();
        using var link = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_whatsapp_link_case", new
        {
            caseId = Guid.NewGuid(), messageIds = new[] { id }, operationKey = "mcp:classifier-link"
        }));
        Assert.Contains("eligibleOnly", await ReadErrorTextAsync(link), StringComparison.Ordinal);
        using var linkWithoutVersions = await PostMcpAsync(client, token, ToolCallPayload(9, "pegasus_whatsapp_link_case", new
        {
            caseId = Guid.NewGuid(), messageIds = new[] { id }, operationKey = "mcp:classifier-link-versions", eligibleOnly = true
        }));
        Assert.Contains("expectedVersions", await ReadErrorTextAsync(linkWithoutVersions), StringComparison.Ordinal);
        using var linkWithFollowOn = await PostMcpAsync(client, token, ToolCallPayload(10, "pegasus_whatsapp_link_case", new
        {
            caseId = Guid.NewGuid(), messageIds = new[] { id }, operationKey = "mcp:classifier-follow-on",
            eligibleOnly = true, recordChase = true
        }));
        Assert.Contains("eligibleOnly", await ReadErrorTextAsync(linkWithFollowOn), StringComparison.Ordinal);
        using var mark = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_whatsapp_mark_no_case", new
        {
            messageIds = new[] { id }, decision = "NoCaseNeeded", operationKey = "mcp:classifier-mark"
        }));
        Assert.Contains("eligibleOnly", await ReadErrorTextAsync(mark), StringComparison.Ordinal);
        using var missingVersions = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_whatsapp_mark_no_case", new
        {
            messageIds = new[] { id }, decision = "NoCaseNeeded", operationKey = "mcp:classifier-versions", eligibleOnly = true
        }));
        Assert.Contains("expectedVersions", await ReadErrorTextAsync(missingVersions), StringComparison.Ordinal);

        using (var scope = classifier.Services.CreateScope())
        {
            var administrator = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
            var registry = scope.ServiceProvider.GetRequiredService<AutomationClientRegistry>();
            await registry.SetEnabledAsync(false, administrator, "Integration-test stop", Guid.NewGuid().ToString("N"), CancellationToken.None);
        }
        using var stopped = await PostMcpAsync(client, token,
            ToolCallPayload(8, "pegasus_whatsapp_message_list", new { undecidedOnly = true }));
        Assert.Contains("disabled", await ReadErrorTextAsync(stopped), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TheWhatsAppToolsNeedTheWhatsAppScope()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var someone = Guid.NewGuid();
        using var client = mcpFactory.CreateClient();
        var casework = await RequestTokenAsync(
            client,
            string.Join(' ', AutomationMcp.Scopes.Where(scope => scope != AutomationMcp.WhatsAppScope)));

        var calls = new (string Tool, object Arguments)[]
        {
            ("pegasus_whatsapp_status", new { }),
            ("pegasus_whatsapp_chat_list", new { }),
            ("pegasus_whatsapp_chat_get", new { chatId = someone }),
            ("pegasus_whatsapp_message_list", new { chatId = someone }),
            ("pegasus_whatsapp_message_window", new { messageId = someone }),
            ("pegasus_whatsapp_search", new { text = "plate" }),
            ("pegasus_whatsapp_media_download", new { messageId = someone }),
            ("pegasus_whatsapp_link_case", new { caseId = someone, messageIds = new[] { someone }, operationKey = "mcp:denied-link" }),
            ("pegasus_whatsapp_unlink_case", new { caseId = someone, messageId = someone, operationKey = "mcp:denied-unlink" }),
            ("pegasus_whatsapp_mark_no_case", new { messageIds = new[] { someone }, decision = "NoCaseNeeded", operationKey = "mcp:denied-mark" }),
            ("pegasus_whatsapp_chat_set_category", new { chatId = someone, category = "Private", expectedVersion = 1, operationKey = "mcp:denied-category" })
        };
        var id = 1;
        foreach (var (tool, arguments) in calls)
        {
            using var response = await PostMcpAsync(client, casework, ToolCallPayload(id++, tool, arguments));
            await AssertScopeDeniedAsync(response, AutomationMcp.WhatsAppScope);
        }

        Assert.Equal(calls.Length, await CountScopeDenialsAsync(factory));
    }

    [Fact]
    public async Task AWhatsAppTokenListsExactlyTheWhatsAppToolsAndOnlyTheReadsAreMarkedReadOnly()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.WhatsAppScope);

        using var list = await PostMcpAsync(client, token, ToolsListPayload(1));
        using var document = await ReadJsonRpcAsync(list);
        var tools = document.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray().ToList();

        // The classifier's run record is reached from this scope too (the mail classifier's own as well).
        Assert.Equal(
            WhatsAppTools,
            tools.Select(tool => tool.GetProperty("name").GetString()!).OrderBy(name => name, StringComparer.Ordinal).ToArray());
        var listMessages = tools.Single(tool => tool.GetProperty("name").GetString() == "pegasus_whatsapp_message_list");
        var inputSchema = listMessages.GetProperty("inputSchema");
        var directionSchema = inputSchema.GetProperty("properties").GetProperty("direction");
        var directionDescription = directionSchema.GetProperty("description").GetString();
        Assert.Contains("inbound", directionDescription, StringComparison.Ordinal);
        Assert.Contains("outbound", directionDescription, StringComparison.Ordinal);
        foreach (var tool in tools)
        {
            var name = tool.GetProperty("name").GetString()!;
            var readOnly = tool.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean();
            Assert.Equal(ReadTools.Contains(name, StringComparer.Ordinal), readOnly);
            Assert.False(tool.GetProperty("annotations").GetProperty("openWorldHint").GetBoolean(), name);
        }
    }

    [Fact]
    public async Task StatusSurfacesEveryConfiguredReaderIncludingNeverReported()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var baseMcp = WithAutomationMcp(factory);
        using var mcpFactory = baseMcp.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("WhatsApp:Readers:alex:Token", "mcp-status-alex-token");
            builder.UseSetting("WhatsApp:Readers:office2:Token", "mcp-status-office2-token");
        });
        var now = DateTimeOffset.UtcNow;
        var walAt = now.AddMinutes(-2);
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IWhatsAppBridgeStates>();
            await bridge.RecordAsync(
                "alex",
                new WhatsAppBridgeHealthReport("CEALEX-MAY25", true, 41, 12, 0, 0, 0, null, false, walAt, 5_000_000),
                batchAccepted: true,
                now,
                CancellationToken.None);
        }

        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.WhatsAppScope);

        using var status = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_whatsapp_status", new { }));
        var structured = await ReadStructuredContentAsync(status);
        Assert.Equal("Current", structured.GetProperty("bridge").GetString());
        Assert.Equal(walAt, structured.GetProperty("lastWalWriteUtc").GetDateTimeOffset());
        var readers = structured.GetProperty("readers").EnumerateArray().ToList();
        Assert.Equal(2, readers.Count);
        Assert.Equal("alex", readers[0].GetProperty("readerId").GetString());
        Assert.Equal("alex (CEALEX-MAY25)", readers[0].GetProperty("label").GetString());
        Assert.Equal("Current", readers[0].GetProperty("bridge").GetString());
        Assert.Equal("None", readers[0].GetProperty("reason").GetString());
        Assert.Equal(walAt, readers[0].GetProperty("lastWalWriteUtc").GetDateTimeOffset());
        Assert.Equal("office2", readers[1].GetProperty("readerId").GetString());
        Assert.Equal("office2", readers[1].GetProperty("label").GetString());
        Assert.Equal("Configured", readers[1].GetProperty("bridge").GetString());
        Assert.Equal("NeverReported", readers[1].GetProperty("reason").GetString());

        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IWhatsAppBridgeStates>();
            await bridge.RecordAsync("office2",
                new WhatsAppBridgeHealthReport("OFFICE-2", true, 41, 12, 0, 0, 0, null, false, now.AddDays(-7), 5_000_000),
                batchAccepted: true, now, CancellationToken.None);
        }
        using var updated = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_whatsapp_status", new { }));
        var current = await ReadStructuredContentAsync(updated);
        Assert.Equal("Current", current.GetProperty("bridge").GetString());
        var updatedReaders = current.GetProperty("readers").EnumerateArray().ToList();
        Assert.Equal("StoreUnchanged", updatedReaders[1].GetProperty("reason").GetString());
    }

    [Fact]
    public async Task StatusAndTheReadsAnswerFromTheRetainedMessages()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        await SeedMessagesAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.WhatsAppScope);

        using (var status = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_whatsapp_status", new { })))
        {
            var structured = await ReadStructuredContentAsync(status);
            Assert.Equal(WhatsAppRetention.DefaultDays, structured.GetProperty("retentionDays").GetInt32());
            Assert.Equal("Configured", structured.GetProperty("bridge").GetString());
            Assert.Equal(2, structured.GetProperty("chatsNeedingCase").GetInt32());
            Assert.Empty(structured.GetProperty("readers").EnumerateArray());
        }

        Guid chatId;
        using (var chatList = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_whatsapp_chat_list", new { scope = "NeedsCase" })))
        {
            var structured = await ReadStructuredContentAsync(chatList);
            Assert.Equal(2, structured.GetProperty("total").GetInt32());
            chatId = structured.GetProperty("chats").EnumerateArray()
                .Single(chat => chat.GetProperty("name").GetString() == "A garage")
                .GetProperty("chatId").GetGuid();
        }

        using (var bad = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_whatsapp_chat_list", new { scope = "Everything" })))
        {
            Assert.Contains("The scope must be one of", await RefusalAsync(bad), StringComparison.Ordinal);
        }

        Guid middle;
        using (var thread = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_whatsapp_chat_get", new { chatId })))
        {
            var structured = await ReadStructuredContentAsync(thread);
            Assert.Equal("A garage", structured.GetProperty("chat").GetProperty("chat").GetProperty("name").GetString());
            var messages = structured.GetProperty("messages").EnumerateArray().ToList();
            Assert.Equal(3, messages.Count);
            Assert.Equal(
                "Third",
                messages[0].GetProperty("message").GetProperty("body").GetString());
            middle = messages[1].GetProperty("message").GetProperty("messageId").GetGuid();
        }

        using (var window = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_whatsapp_message_window", new
        {
            messageId = middle, before = 1, after = 1
        })))
        {
            var structured = await ReadStructuredContentAsync(window);
            Assert.Equal(middle, structured.GetProperty("targetMessageId").GetGuid());
            Assert.Equal(
                ["First", "Second plate AB12", "Third"],
                structured.GetProperty("messages").EnumerateArray()
                    .Select(item => item.GetProperty("message").GetProperty("body").GetString()!)
                    .ToArray());
        }

        using (var oneSide = await PostMcpAsync(client, token, ToolCallPayload(6, "pegasus_whatsapp_message_window", new
        {
            messageId = middle, before = 0, after = 0
        })))
        {
            Assert.Single((await ReadStructuredContentAsync(oneSide)).GetProperty("messages").EnumerateArray());
        }

        using (var found = await PostMcpAsync(client, token, ToolCallPayload(7, "pegasus_whatsapp_search", new { text = "plate AB12" })))
        {
            var structured = await ReadStructuredContentAsync(found);
            var hit = Assert.Single(structured.GetProperty("messages").EnumerateArray());
            Assert.Equal("Second plate AB12", hit.GetProperty("body").GetString());
        }

        using (var listed = await PostMcpAsync(client, token, ToolCallPayload(8, "pegasus_whatsapp_message_list", new { chatId, take = 2 })))
        {
            var structured = await ReadStructuredContentAsync(listed);
            Assert.Equal(2, structured.GetProperty("messages").GetArrayLength());
            Assert.Equal(JsonValueKind.Object, structured.GetProperty("next").ValueKind);
        }

        using (var neither = await PostMcpAsync(client, token, ToolCallPayload(9, "pegasus_whatsapp_message_list", new { })))
        {
            Assert.Contains("exactly one of chatId, caseId and contactOrganizationId", await RefusalAsync(neither), StringComparison.Ordinal);
        }

        using (var missing = await PostMcpAsync(client, token, ToolCallPayload(10, "pegasus_whatsapp_message_window", new { messageId = Guid.NewGuid() })))
        {
            Assert.Contains("The message was not found.", await RefusalAsync(missing), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task MessageListRefusesFiltersOutsideTheirScope()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.WhatsAppScope);
        var contactFilters = new Dictionary<string, object>
        {
            ["sinceUtc"] = At,
            ["text"] = "example",
            ["registration"] = "AB12CDE",
            ["notOnCaseId"] = Guid.NewGuid()
        };
        var queueFilters = new Dictionary<string, object>
        {
            ["direction"] = "inbound",
            ["unreadOnly"] = true,
            ["hasMedia"] = false,
            ["untilUtc"] = At
        };
        foreach (var scope in new[] { "chatId", "caseId", "undecidedOnly" })
        {
            var filters = scope == "undecidedOnly" ? contactFilters.Concat(queueFilters) : contactFilters;
            foreach (var (name, value) in filters)
            {
                var args = new Dictionary<string, object>
                {
                    [scope] = scope == "undecidedOnly" ? true : Guid.NewGuid(),
                    [name] = value
                };
                using var refused = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_whatsapp_message_list", args));
                using var response = await ReadJsonRpcAsync(refused);
                var error = response.RootElement.GetProperty("error");
                Assert.Equal(-32602, error.GetProperty("code").GetInt32());
                Assert.Contains(name, error.GetProperty("message").GetString(), StringComparison.Ordinal);
            }
        }
    }

    /// <summary>
    /// The listing by when Pegasus kept a message stands alone, and its upper
    /// bound belongs to it.
    /// </summary>
    [Fact]
    public async Task MessageListByWhenPegasusKeptThemStandsAlone()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        await SeedMessagesAsync(mcpFactory);
        var database = await factory.DatabaseAsync;
        var late = At.AddDays(1);
        await database.ExecuteAsync(
            $"UPDATE RetainedWhatsAppMessages SET RetainedAtUtc = '{late:O}' WHERE ProviderMessageId IN (N'm-1', N'm-other')");
        var chatId = await database.ScalarAsync<Guid>($"SELECT Id FROM WhatsAppChats WHERE ChatJid = N'{ContactChat}'");
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.WhatsAppScope);

        using (var listed = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_whatsapp_message_list", new { retainedAfterUtc = At, retainedUntilUtc = late })))
        {
            var rows = (await ReadStructuredContentAsync(listed)).GetProperty("messages").EnumerateArray().ToArray();
            Assert.Equal(["m-other", "m-1"], rows.Select(row => row.GetProperty("providerMessageId").GetString()!).ToArray());
            Assert.All(rows, row => Assert.Equal(late, row.GetProperty("retainedAtUtc").GetDateTimeOffset()));
        }

        using (var narrowed = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_whatsapp_message_list", new { retainedAfterUtc = At, untilUtc = At.AddMinutes(1) })))
        {
            var row = Assert.Single((await ReadStructuredContentAsync(narrowed)).GetProperty("messages").EnumerateArray());
            Assert.Equal("m-1", row.GetProperty("providerMessageId").GetString());
        }

        using (var withChat = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_whatsapp_message_list", new { chatId, retainedAfterUtc = At })))
        {
            Assert.Contains("retainedAfterUtc alone", await RefusalAsync(withChat), StringComparison.Ordinal);
        }

        using (var withUndecided = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_whatsapp_message_list", new { undecidedOnly = true, retainedAfterUtc = At })))
        {
            Assert.Contains("undecidedOnly stands alone", await RefusalAsync(withUndecided), StringComparison.Ordinal);
        }

        object[] misplaced =
        [
            new { chatId, retainedUntilUtc = late },
            new { undecidedOnly = true, retainedUntilUtc = late }
        ];
        foreach (var arguments in misplaced)
        {
            using var refused = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_whatsapp_message_list", arguments));
            using var response = await ReadJsonRpcAsync(refused);
            var error = response.RootElement.GetProperty("error");
            Assert.Equal(-32602, error.GetProperty("code").GetInt32());
            Assert.Contains("retainedUntilUtc", error.GetProperty("message").GetString(), StringComparison.Ordinal);
        }

        DateTimeOffset[] invertedUntil = [At, At.AddMinutes(-1)];
        foreach (var until in invertedUntil)
        {
            using var inverted = await PostMcpAsync(
                client,
                token,
                ToolCallPayload(6, "pegasus_whatsapp_message_list", new { retainedAfterUtc = At, retainedUntilUtc = until }));
            Assert.Contains("retainedAfterUtc must be earlier than retainedUntilUtc.", await RefusalAsync(inverted), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ClassifierQueueRefusesEitherMediaFilterValue()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.WhatsAppScope);
        foreach (var value in new[] { true, false })
        {
            using var refused = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_whatsapp_message_list", new { undecidedOnly = true, hasMedia = value }));
            using var response = await ReadJsonRpcAsync(refused);
            var error = response.RootElement.GetProperty("error");
            Assert.Equal(-32602, error.GetProperty("code").GetInt32());
            Assert.Contains("hasMedia", error.GetProperty("message").GetString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task MessageListBindsMediaTrueFalseAndOmitted()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        await SeedMessagesAsync(mcpFactory);
        var database = await factory.DatabaseAsync;
        await database.ExecuteAsync("UPDATE RetainedWhatsAppMessages SET FileName = N'photo.jpg' WHERE ProviderMessageId = N'm-2'");
        var chatId = await database.ScalarAsync<Guid>($"SELECT Id FROM WhatsAppChats WHERE ChatJid = N'{ContactChat}'");
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.WhatsAppScope);
        using (var media = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_whatsapp_message_list", new { chatId, hasMedia = true })))
        {
            var row = Assert.Single((await ReadStructuredContentAsync(media)).GetProperty("messages").EnumerateArray());
            Assert.Equal("m-2", row.GetProperty("providerMessageId").GetString());
            Assert.True(row.GetProperty("hasFile").GetBoolean());
            Assert.False(row.GetProperty("fileKept").GetBoolean());
        }
        using (var noMedia = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_whatsapp_message_list", new { chatId, hasMedia = false })))
        {
            Assert.Equal(2, (await ReadStructuredContentAsync(noMedia)).GetProperty("messages").GetArrayLength());
        }
        using (var all = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_whatsapp_message_list", new { chatId })))
        {
            Assert.Equal(3, (await ReadStructuredContentAsync(all)).GetProperty("messages").GetArrayLength());
        }
    }

    [Fact]
    public async Task MessageListBindsDirectionUnreadAndUntilBeforePagingAndRejectsInvalidDirection()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        await SeedMessagesAsync(mcpFactory);
        var database = await factory.DatabaseAsync;
        await database.ExecuteAsync("UPDATE RetainedWhatsAppMessages SET FromMe = 1, IsUnreadInChat = 1 WHERE ProviderMessageId = N'm-2'");
        var chatId = await database.ScalarAsync<Guid>($"SELECT Id FROM WhatsAppChats WHERE ChatJid = N'{ContactChat}'");
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.WhatsAppScope);
        using (var filtered = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_whatsapp_message_list", new
        {
            chatId, direction = "outbound", unreadOnly = true, untilUtc = At.AddMinutes(2), take = 1
        })))
        {
            var row = Assert.Single((await ReadStructuredContentAsync(filtered)).GetProperty("messages").EnumerateArray());
            Assert.Equal("m-2", row.GetProperty("providerMessageId").GetString());
        }
        using (var inbound = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_whatsapp_message_list", new
        {
            chatId, direction = "inbound", untilUtc = At.AddMinutes(1)
        })))
        {
            var row = Assert.Single((await ReadStructuredContentAsync(inbound)).GetProperty("messages").EnumerateArray());
            Assert.Equal("m-1", row.GetProperty("providerMessageId").GetString());
        }
        using (var invalidScope = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_whatsapp_message_list", new
        {
            undecidedOnly = true, unreadOnly = true
        })))
        {
            using var response = await ReadJsonRpcAsync(invalidScope);
            Assert.Equal(-32602, response.RootElement.GetProperty("error").GetProperty("code").GetInt32());
            Assert.Contains("unreadOnly", response.RootElement.GetProperty("error").GetProperty("message").GetString(), StringComparison.Ordinal);
        }
        foreach (var value in new[] { "1", "sideways", "" })
        {
            using var invalid = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_whatsapp_message_list", new { chatId, direction = value }));
            using var response = await ReadJsonRpcAsync(invalid);
            var error = response.RootElement.GetProperty("error");
            Assert.Equal(-32602, error.GetProperty("code").GetInt32());
            Assert.Contains("direction", error.GetProperty("message").GetString(), StringComparison.Ordinal);
        }
        using (var invalidNumber = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_whatsapp_message_list", new { chatId, direction = 1 })))
        {
            using var response = await ReadJsonRpcAsync(invalidNumber);
            var root = response.RootElement;
            Assert.True(root.TryGetProperty("error", out _) ||
                (root.TryGetProperty("result", out var result) && result.TryGetProperty("isError", out var error) && error.GetBoolean()), root.ToString());
        }
    }

    [Fact]
    public async Task TheUndecidedListingStandsAloneAndCarriesEachRowsDecisionAndVersion()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        await SeedMessagesAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.WhatsAppScope);

        // The listing is cut off at the rule's look-back: messages retained moments ago are not offered yet.
        using (var tooSoon = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_whatsapp_message_list", new { undecidedOnly = true })))
        {
            Assert.Empty((await ReadStructuredContentAsync(tooSoon)).GetProperty("messages").EnumerateArray());
        }

        await BackDateRetentionAsync(factory, "m-1", "m-2", "m-3", "m-other");
        using (var listed = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_whatsapp_message_list", new { undecidedOnly = true })))
        {
            var structured = await ReadStructuredContentAsync(listed);
            var rows = structured.GetProperty("messages").EnumerateArray().ToList();
            Assert.Equal(
                ["Elsewhere", "Third", "Second plate AB12", "First"],
                rows.Select(row => row.GetProperty("body").GetString()!).ToArray());
            Assert.All(rows, row => Assert.Equal("Undecided", row.GetProperty("decision").GetString()));
            Assert.All(rows, row => Assert.Equal(1, row.GetProperty("version").GetInt64()));
            Assert.Equal(JsonValueKind.Null, structured.GetProperty("next").ValueKind);
        }

        using (var narrowed = await PostMcpAsync(
            client, token, ToolCallPayload(3, "pegasus_whatsapp_message_list", new { undecidedOnly = true, chatId = Guid.NewGuid() })))
        {
            Assert.Contains("undecidedOnly stands alone", await RefusalAsync(narrowed), StringComparison.Ordinal);
        }

        // A window carries plateReads (none here) and the same decision and version per message.
        var middle = await MessageIdAsync(factory, "m-2");
        using (var window = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_whatsapp_message_window", new { messageId = middle })))
        {
            var structured = await ReadStructuredContentAsync(window);
            Assert.Empty(structured.GetProperty("plateReads").EnumerateObject());
            Assert.All(
                structured.GetProperty("messages").EnumerateArray(),
                item => Assert.Equal("Undecided", item.GetProperty("message").GetProperty("decision").GetString()));
        }

        // A decision takes a message out of the listing.
        var third = await MessageIdAsync(factory, "m-3");
        using (var marked = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_whatsapp_mark_no_case", new
        {
            messageIds = new[] { third }, decision = "NoCaseNeeded", operationKey = "mcp:listing-mark", reason = "Chatter."
        })))
        {
            Assert.Equal(1, (await ReadStructuredContentAsync(marked)).GetProperty("marked").GetInt32());
        }

        using (var again = await PostMcpAsync(client, token, ToolCallPayload(6, "pegasus_whatsapp_message_list", new { undecidedOnly = true })))
        {
            Assert.Equal(
                ["Elsewhere", "Second plate AB12", "First"],
                (await ReadStructuredContentAsync(again)).GetProperty("messages").EnumerateArray()
                    .Select(row => row.GetProperty("body").GetString()!).ToArray());
        }
    }

    [Fact]
    public async Task AnEligibleOnlyWriteReportsEachMessageAndRefusesWhatItNeeds()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        await SeedMessagesAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.WhatsAppScope);
        var first = await MessageIdAsync(factory, "m-1");
        var second = await MessageIdAsync(factory, "m-2");
        var third = await MessageIdAsync(factory, "m-3");
        var missing = Guid.NewGuid();

        using (var noVersions = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_whatsapp_link_case", new
        {
            caseId, messageIds = new[] { first }, operationKey = "mcp:wa-link-e1", eligibleOnly = true
        })))
        {
            Assert.Contains("eligibleOnly needs the version of every message", await RefusalAsync(noVersions), StringComparison.Ordinal);
        }

        using (var followOn = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_whatsapp_link_case", new
        {
            caseId, messageIds = new[] { first }, operationKey = "mcp:wa-link-e2", eligibleOnly = true, fileAs = "document",
            expectedVersions = new[] { new { messageId = first, version = 1 } }
        })))
        {
            Assert.Contains("eligibleOnly is a plain link", await RefusalAsync(followOn), StringComparison.Ordinal);
        }

        using (var versionsAlone = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_whatsapp_link_case", new
        {
            caseId, messageIds = new[] { first }, operationKey = "mcp:wa-link-e3", expectedVersions = new[] { new { messageId = first, version = 1 } }
        })))
        {
            Assert.Contains("expectedVersions belong with eligibleOnly", await RefusalAsync(versionsAlone), StringComparison.Ordinal);
        }

        // A message marked beforehand is left; a message the key linked before is already linked; a stale one changed.
        using (var marked = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_whatsapp_mark_no_case", new
        {
            messageIds = new[] { third }, decision = "NoCaseNeeded", operationKey = "mcp:wa-mark-e1", reason = "Chatter."
        })))
        {
            Assert.Equal(1, (await ReadStructuredContentAsync(marked)).GetProperty("marked").GetInt32());
        }

        // Changing the other chat's visibility makes its message eligible without
        // changing the version the caller saw. A retry must never add it to the Case.
        var other = await MessageIdAsync(factory, "m-other");
        var database = await factory.DatabaseAsync;
        await database.ExecuteAsync($"UPDATE WhatsAppChats SET AuditSeedCategory = N'Private' WHERE ChatJid = N'{OtherChat}'");
        var batch = new
        {
            caseId, messageIds = new[] { first, second, third, missing, other }, operationKey = "mcp:wa-link-e4", reason = "Repairer's photos.",
            eligibleOnly = true,
            expectedVersions = new[]
            {
                new { messageId = first, version = 1 }, new { messageId = second, version = 5 },
                new { messageId = third, version = 2 }, new { messageId = missing, version = 1 },
                new { messageId = other, version = 1 }
            }
        };
        using (var linked = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_whatsapp_link_case", batch)))
        {
            var structured = await ReadStructuredContentAsync(linked);
            Assert.Equal(1, structured.GetProperty("linked").GetInt32());
            Assert.Equal(0, structured.GetProperty("alreadyLinked").GetInt32());
            Assert.Equal(4, structured.GetProperty("left").GetInt32());
            Assert.Collection(
                structured.GetProperty("messages").EnumerateArray(),
                item => Assert.Equal("linked", item.GetProperty("outcome").GetString()),
                item => Assert.Equal("changed", item.GetProperty("outcome").GetString()),
                item => Assert.Equal("decided", item.GetProperty("outcome").GetString()),
                item => Assert.Equal("not_found", item.GetProperty("outcome").GetString()),
                item => Assert.Equal("hidden_chat", item.GetProperty("outcome").GetString()));
        }

        // The receipt keeps the reasons as the words the tool answers.
        using (var receipt = JsonDocument.Parse(await database.ScalarAsync<string>(
            "SELECT ResultJson FROM WhatsAppCaseLinkReplays WHERE OperationKey = N'mcp:wa-link-e4'")))
        {
            var skipped = receipt.RootElement.GetProperty("Skipped");
            Assert.Equal(4, skipped.EnumerateObject().Count());
            Assert.Equal("changed", skipped.GetProperty(second.ToString("D")).GetString());
            Assert.Equal("decided", skipped.GetProperty(third.ToString("D")).GetString());
            Assert.Equal("not_found", skipped.GetProperty(missing.ToString("D")).GetString());
            Assert.Equal("hidden_chat", skipped.GetProperty(other.ToString("D")).GetString());
        }

        await database.ExecuteAsync($"UPDATE WhatsAppChats SET AuditSeedCategory = NULL WHERE ChatJid = N'{OtherChat}'");
        async Task AssertReplayAsync(int rpcId, string firstOutcome, int alreadyLinked)
        {
            using var replay = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_whatsapp_link_case", batch));
            var structured = await ReadStructuredContentAsync(replay);
            Assert.Equal(0, structured.GetProperty("linked").GetInt32());
            Assert.Equal(alreadyLinked, structured.GetProperty("alreadyLinked").GetInt32());
            Assert.Equal(5 - alreadyLinked, structured.GetProperty("left").GetInt32());
            Assert.True(structured.GetProperty("isReplay").GetBoolean());
            Assert.Collection(structured.GetProperty("messages").EnumerateArray(),
                item => Assert.Equal(firstOutcome, item.GetProperty("outcome").GetString()),
                item => Assert.Equal("changed", item.GetProperty("outcome").GetString()),
                item => Assert.Equal("decided", item.GetProperty("outcome").GetString()),
                item => Assert.Equal("not_found", item.GetProperty("outcome").GetString()),
                item => Assert.Equal("hidden_chat", item.GetProperty("outcome").GetString()));
            Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppMessageCaseLinks"));
            Assert.Equal(1, await database.ScalarAsync<int>(
                "SELECT COUNT(*) FROM ActionHistory WHERE EventKind = N'whatsapp_message_linked' AND CorrelationId = N'mcp:wa-link-e4'"));
        }
        await AssertReplayAsync(6, "already_linked", 1);
        using (var unlink = await PostMcpAsync(client, token, ToolCallPayload(62, "pegasus_whatsapp_unlink_case", new
        {
            caseId, messageId = first, operationKey = "mcp:wa-end-e4", reason = "Wrong Case."
        })))
            Assert.False((await ReadStructuredContentAsync(unlink)).GetProperty("replayed").GetBoolean());
        await AssertReplayAsync(63, "was_unlinked", 0);

        using (var changedLink = await PostMcpAsync(client, token, ToolCallPayload(61, "pegasus_whatsapp_link_case", new
        {
            caseId, messageIds = new[] { first }, operationKey = "mcp:wa-link-e4", eligibleOnly = true,
            expectedVersions = new[] { new { messageId = first, version = 1 } }
        })))
            Assert.NotEmpty(await RefusalAsync(changedLink));

        // Marking acting only on what was read leaves a message not at the version read, and takes one that is.
        using (var stale = await PostMcpAsync(client, token, ToolCallPayload(7, "pegasus_whatsapp_mark_no_case", new
        {
            messageIds = new[] { second, missing }, decision = "NoCaseNeeded", operationKey = "mcp:wa-mark-e2",
            eligibleOnly = true, expectedVersions = new[] { new { messageId = second, version = 5 }, new { messageId = missing, version = 1 } }
        })))
        {
            var structured = await ReadStructuredContentAsync(stale);
            Assert.Equal(0, structured.GetProperty("marked").GetInt32());
            Assert.Collection(
                structured.GetProperty("messages").EnumerateArray(),
                item => Assert.Equal("changed", item.GetProperty("outcome").GetString()),
                item => Assert.Equal("not_found", item.GetProperty("outcome").GetString()));
        }

        // Only "First" was linked. The next message has no evidence of
        // its own, so its mark at the current version can proceed.
        using (var neighbour = await PostMcpAsync(client, token, ToolCallPayload(8, "pegasus_whatsapp_mark_no_case", new
        {
            messageIds = new[] { second }, decision = "NoCaseNeeded", operationKey = "mcp:wa-mark-e3", reason = "Chatter.",
            eligibleOnly = true, expectedVersions = new[] { new { messageId = second, version = 1 } }
        })))
        {
            var structured = await ReadStructuredContentAsync(neighbour);
            Assert.Equal(1, structured.GetProperty("marked").GetInt32());
            Assert.Equal("marked", structured.GetProperty("messages")[0].GetProperty("outcome").GetString());
        }

        using (var fresh = await PostMcpAsync(client, token, ToolCallPayload(9, "pegasus_whatsapp_mark_no_case", new
        {
            messageIds = new[] { other }, decision = "NoCaseNeeded", operationKey = "mcp:wa-mark-e4", reason = "Chatter.",
            eligibleOnly = true, expectedVersions = new[] { new { messageId = other, version = 1 } }
        })))
        {
            Assert.Equal(1, (await ReadStructuredContentAsync(fresh)).GetProperty("marked").GetInt32());
        }
    }

    [Fact]
    public async Task AFileIsHandedOverInlineAndAMessageWithNoFileIsRefused()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        await SeedMessagesAsync(mcpFactory);
        var content = "Plate AB12 CDE seen on the left rear."u8.ToArray();
        await StageFileAsync(mcpFactory, "m-file", content);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.WhatsAppScope);
        var fileMessage = await MessageIdAsync(factory, "m-file");
        var plain = await MessageIdAsync(factory, "m-1");

        using (var download = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_whatsapp_media_download", new { messageId = fileMessage })))
        {
            var (blocks, structured) = await ReadToolResultAsync(download);
            Assert.True(structured.GetProperty("contentIncluded").GetBoolean());
            Assert.Equal("text/plain", structured.GetProperty("mediaType").GetString());
            Assert.Equal(content.Length, structured.GetProperty("contentLength").GetInt64());
            Assert.Equal(Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant(), structured.GetProperty("sha256").GetString());
            Assert.Contains(
                blocks.EnumerateArray(),
                block => block.TryGetProperty("text", out var text)
                    && text.GetString() == Encoding.UTF8.GetString(content));
        }

        using (var none = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_whatsapp_media_download", new { messageId = plain })))
        {
            Assert.Contains("no file Pegasus holds", await RefusalAsync(none), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task WhatsAppPdfDownloadKeepsLowTextPagesAsTextOnly()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        await SeedMessagesAsync(mcpFactory);
        var pdf = IntakeTestEvidence.CreatePdf("Estimate total 1234.56 pounds for the nearside door.");
        await StageFileAsync(mcpFactory, "m-pdf", pdf, "scan.pdf", "application/pdf");
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.WhatsAppScope);
        var messageId = await MessageIdAsync(factory, "m-pdf");

        using var download = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(3, "pegasus_whatsapp_media_download", new { messageId }));
        var (blocks, structured) = await ReadToolResultAsync(download);
        Assert.True(structured.GetProperty("contentIncluded").GetBoolean());
        Assert.NotEmpty(blocks.EnumerateArray());
        Assert.All(blocks.EnumerateArray(), block => Assert.Equal("text", block.GetProperty("type").GetString()));
        var text = string.Concat(blocks.EnumerateArray().Select(block => block.GetProperty("text").GetString()));
        Assert.Contains("Page 1 of 1 (little readable text; this page needs OCR)", text, StringComparison.Ordinal);
        Assert.Contains("Estimate total 1234.56", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AWhatsAppPdfCutShortToTheInlineLimitPointsAtNoContentUrl()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        await SeedMessagesAsync(mcpFactory);
        var pdf = IntakeTestEvidence.CreateMultiPagePdf(
            "First page " + new string('A', 100),
            "Second page " + new string('B', 100),
            "Third page " + new string('C', 100));
        await StageFileAsync(mcpFactory, "m-pdf", pdf, "pages.pdf", "application/pdf");
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.WhatsAppScope);
        var messageId = await MessageIdAsync(factory, "m-pdf");

        // The header, two pages with their headings and the notice fit the 500 bytes; page 3 does not.
        using var download = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(1, "pegasus_whatsapp_media_download", new { messageId, maxInlineBytes = 500 }));
        var (blocks, structured) = await ReadToolResultAsync(download);
        const string notice = "Only 2 of 3 pages fit the inline limit of 500 bytes; raise maxInlineBytes.";
        Assert.True(structured.GetProperty("contentIncluded").GetBoolean());
        Assert.Equal(notice, structured.GetProperty("notice").GetString());
        var texts = blocks.EnumerateArray().Select(block => block.GetProperty("text").GetString()!).ToArray();
        Assert.EndsWith(" 3 page(s); text follows per page.", texts[0], StringComparison.Ordinal);
        Assert.Equal(notice, texts[^1]);
        Assert.Equal(4, texts.Length);
        Assert.InRange(texts.Sum(text => System.Text.Encoding.UTF8.GetByteCount(text)), 1, 500);
        Assert.DoesNotContain(texts, text => text.Contains("contentUrl", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AWhatsAppFileThatCannotBeHandedOverInlineIsWithheldWithNoContentUrl()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        await SeedMessagesAsync(mcpFactory);
        var brokenPdf = "not a pdf"u8.ToArray();
        var brokenPhoto = "not a photograph"u8.ToArray();
        await StageFileAsync(mcpFactory, "m-pdf", brokenPdf, "broken.pdf", "application/pdf");
        await StageFileAsync(mcpFactory, "m-photo", brokenPhoto, "broken.jpg", "image/jpeg");
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.WhatsAppScope);

        await AssertWithheldAsync(
            2,
            await MessageIdAsync(factory, "m-pdf"),
            "broken.pdf",
            "application/pdf",
            brokenPdf,
            "The PDF could not be read for text; Pegasus has no other way to hand a WhatsApp file over.");
        await AssertWithheldAsync(
            3,
            await MessageIdAsync(factory, "m-photo"),
            "broken.jpg",
            "image/jpeg",
            brokenPhoto,
            "The image could not be rendered within 102400 bytes; Pegasus has no other way to hand a WhatsApp file over.");

        async Task AssertWithheldAsync(int call, Guid messageId, string fileName, string mediaType, byte[] content, string notice)
        {
            using var download = await PostMcpAsync(
                client,
                token,
                ToolCallPayload(call, "pegasus_whatsapp_media_download", new { messageId }));
            var (blocks, structured) = await ReadToolResultAsync(download);
            Assert.False(structured.GetProperty("contentIncluded").GetBoolean());
            Assert.Equal(notice, structured.GetProperty("notice").GetString());
            var sha256 = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
            Assert.Equal(
                $"{fileName} ({mediaType}, {content.Length} bytes, SHA-256 {sha256}). {notice}",
                Assert.Single(blocks.EnumerateArray()).GetProperty("text").GetString());
        }
    }

    [Fact]
    public async Task LinkingUnlinkingAndMarkingReplayByKeyAndNeverOverwriteADecision()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        await SeedMessagesAsync(mcpFactory);
        var first = await MessageIdAsync(factory, "m-1");
        var second = await MessageIdAsync(factory, "m-2");
        var third = await MessageIdAsync(factory, "m-3");
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.WhatsAppScope);

        using (var link = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_whatsapp_link_case", new
        {
            caseId, messageIds = new[] { first, second }, operationKey = "mcp:wa-link-1", reason = "Repairer's photos."
        })))
        {
            var structured = await ReadStructuredContentAsync(link);
            Assert.Equal(2, structured.GetProperty("linked").GetInt32());
            Assert.Equal(0, structured.GetProperty("alreadyLinked").GetInt32());
        }

        using (var replay = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_whatsapp_link_case", new
        {
            caseId, messageIds = new[] { first, second }, operationKey = "mcp:wa-link-1", reason = "Repairer's photos."
        })))
        {
            var structured = await ReadStructuredContentAsync(replay);
            Assert.Equal(0, structured.GetProperty("linked").GetInt32());
            Assert.Equal(2, structured.GetProperty("alreadyLinked").GetInt32());
        }

        using (var onCase = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_whatsapp_message_list", new { caseId })))
        {
            Assert.Equal(2, (await ReadStructuredContentAsync(onCase)).GetProperty("messages").GetArrayLength());
        }

        // A linked message is not chatter; an undecided one is marked once; a decision is never overwritten.
        using (var mark = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_whatsapp_mark_no_case", new
        {
            messageIds = new[] { first, third }, decision = "NoCaseNeeded", operationKey = "mcp:wa-mark-1"
        })))
        {
            var structured = await ReadStructuredContentAsync(mark);
            Assert.Equal(1, structured.GetProperty("marked").GetInt32());
            Assert.Equal(
                ["stands_linked", "marked"],
                structured.GetProperty("messages").EnumerateArray()
                    .Select(item => item.GetProperty("outcome").GetString()!)
                    .ToArray());
        }

        using (var again = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_whatsapp_mark_no_case", new
        {
            messageIds = new[] { third }, decision = "NoCaseNeeded", operationKey = "mcp:wa-mark-1"
        })))
        {
            var structured = await ReadStructuredContentAsync(again);
            Assert.Equal(0, structured.GetProperty("marked").GetInt32());
            Assert.Equal("already_marked", structured.GetProperty("messages")[0].GetProperty("outcome").GetString());
        }

        using (var other = await PostMcpAsync(client, token, ToolCallPayload(6, "pegasus_whatsapp_mark_no_case", new
        {
            messageIds = new[] { third }, decision = "PrePegasusCase", operationKey = "mcp:wa-mark-2"
        })))
        {
            Assert.Equal(
                "already_decided",
                (await ReadStructuredContentAsync(other)).GetProperty("messages")[0].GetProperty("outcome").GetString());
        }

        Assert.Equal(
            "NoCaseNeeded",
            await (await factory.DatabaseAsync).ScalarAsync<string>(
                $"SELECT TriageDisposition FROM RetainedWhatsAppMessages WHERE Id = '{third:D}'"));
        Assert.Equal(
            "Undecided",
            await (await factory.DatabaseAsync).ScalarAsync<string>(
                $"SELECT TriageDisposition FROM RetainedWhatsAppMessages WHERE Id = '{first:D}'"));

        using (var unlink = await PostMcpAsync(client, token, ToolCallPayload(7, "pegasus_whatsapp_unlink_case", new
        {
            caseId, messageId = first, operationKey = "mcp:wa-unlink-1", reason = "Wrong Case."
        })))
        {
            Assert.False((await ReadStructuredContentAsync(unlink)).GetProperty("replayed").GetBoolean());
        }

        using (var unlinkAgain = await PostMcpAsync(client, token, ToolCallPayload(8, "pegasus_whatsapp_unlink_case", new
        {
            caseId, messageId = first, operationKey = "mcp:wa-unlink-1", reason = "Wrong Case."
        })))
        {
            Assert.True((await ReadStructuredContentAsync(unlinkAgain)).GetProperty("replayed").GetBoolean());
        }

        using (var notLinked = await PostMcpAsync(client, token, ToolCallPayload(9, "pegasus_whatsapp_unlink_case", new
        {
            caseId, messageId = third, operationKey = "mcp:wa-unlink-2"
        })))
        {
            Assert.Contains("The message is not linked to this case.", await RefusalAsync(notLinked), StringComparison.Ordinal);
        }

        Assert.Equal(1, await CountHistoryAsync(factory, "pegasus_whatsapp_unlink_case", "Failed"));
        Assert.Equal(2, await CountHistoryAsync(factory, "pegasus_whatsapp_link_case", "Succeeded"));
    }

    [Fact]
    public async Task AChatsCategoryIsSetFromItsVersionReplaysByKeyAndLeavesThePrivateChatOutOfTheLists()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        await SeedMessagesAsync(mcpFactory);
        var database = await factory.DatabaseAsync;
        var chatId = await database.ScalarAsync<Guid>($"SELECT Id FROM WhatsAppChats WHERE ChatJid = N'{OtherChat}'");
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.WhatsAppScope);

        long version;
        using (var read = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_whatsapp_chat_get", new { chatId })))
        {
            var chat = (await ReadStructuredContentAsync(read)).GetProperty("chat");
            Assert.Equal(JsonValueKind.Null, chat.GetProperty("auditSeedCategory").ValueKind);
            version = chat.GetProperty("version").GetInt64();
        }

        using (var all = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_whatsapp_chat_set_category", new
        {
            chatId, category = "All", expectedVersion = version, operationKey = "mcp:wa-category-all"
        })))
        {
            Assert.Contains("The category must be one of: Business, CE internal, Private.", await RefusalAsync(all), StringComparison.Ordinal);
        }

        using (var unknown = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_whatsapp_chat_set_category", new
        {
            chatId = Guid.NewGuid(), category = "Private", expectedVersion = 1, operationKey = "mcp:wa-category-unknown"
        })))
        {
            Assert.Contains("The chat was not found.", await RefusalAsync(unknown), StringComparison.Ordinal);
        }

        using (var made = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_whatsapp_chat_set_category", new
        {
            chatId, category = "private", expectedVersion = version, operationKey = "mcp:wa-category-1"
        })))
        {
            var structured = await ReadStructuredContentAsync(made);
            Assert.Equal("Private", structured.GetProperty("category").GetString());
            Assert.Equal(version + 1, structured.GetProperty("version").GetInt64());
            Assert.False(structured.GetProperty("isReplay").GetBoolean());
            Assert.Equal("mcp:wa-category-1", structured.GetProperty("operationKey").GetString());
        }

        using (var replay = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_whatsapp_chat_set_category", new
        {
            chatId, category = "Private", expectedVersion = version, operationKey = "mcp:wa-category-1"
        })))
        {
            var structured = await ReadStructuredContentAsync(replay);
            Assert.True(structured.GetProperty("isReplay").GetBoolean());
            Assert.Equal(version + 1, structured.GetProperty("version").GetInt64());
        }

        using (var changedRequest = await PostMcpAsync(client, token, ToolCallPayload(6, "pegasus_whatsapp_chat_set_category", new
        {
            chatId, category = "Business", expectedVersion = version + 1, operationKey = "mcp:wa-category-1"
        })))
        {
            Assert.Contains("The operation key was already used with different details.", await RefusalAsync(changedRequest), StringComparison.Ordinal);
        }

        using (var stale = await PostMcpAsync(client, token, ToolCallPayload(7, "pegasus_whatsapp_chat_set_category", new
        {
            chatId, category = "Business", expectedVersion = version, operationKey = "mcp:wa-category-stale"
        })))
        {
            Assert.Contains(
                "The chat changed since it was read; read it again with pegasus_whatsapp_chat_get and retry.",
                await RefusalAsync(stale),
                StringComparison.Ordinal);
        }

        Assert.Equal("Private", await database.ScalarAsync<string>($"SELECT AuditSeedCategory FROM WhatsAppChats WHERE Id = '{chatId:D}'"));
        Assert.Equal(
            1,
            await database.ScalarAsync<int>(
                "SELECT COUNT(*) FROM ActionHistory WHERE EventKind = N'whatsapp_chat_category_set' AND ActorKind = N'Automation'"));

        // The Private chat is out of the chat list and of the messages waiting for a decision.
        using (var chats = await PostMcpAsync(client, token, ToolCallPayload(8, "pegasus_whatsapp_chat_list", new { })))
        {
            var listed = (await ReadStructuredContentAsync(chats)).GetProperty("chats").EnumerateArray()
                .Select(item => item.GetProperty("chatId").GetGuid()).ToArray();
            Assert.DoesNotContain(chatId, listed);
        }

        await BackDateRetentionAsync(factory, "m-1", "m-2", "m-3", "m-other");
        using (var waiting = await PostMcpAsync(client, token, ToolCallPayload(9, "pegasus_whatsapp_message_list", new { undecidedOnly = true })))
        {
            Assert.Equal(
                ["Third", "Second plate AB12", "First"],
                (await ReadStructuredContentAsync(waiting)).GetProperty("messages").EnumerateArray()
                    .Select(row => row.GetProperty("body").GetString()!).ToArray());
        }
    }

    [Fact]
    public async Task AWriteRefusesWhatItMustBeforeAnythingChanges()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        await SeedMessagesAsync(mcpFactory);
        var first = await MessageIdAsync(factory, "m-1");
        var second = await MessageIdAsync(factory, "m-2");
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.WhatsAppScope);

        var refusals = new (object Arguments, string Sentence)[]
        {
            (new { caseId, messageIds = new[] { first }, operationKey = "no-prefix" }, "idempotency operation key"),
            (new { caseId, messageIds = new[] { first }, operationKey = "mcp:" + new string('k', 60) }, "at most 50 characters"),
            (new { caseId, messageIds = Array.Empty<Guid>(), operationKey = "mcp:wa-none" }, "Give 1 to 100 message identifiers."),
            (new { caseId, messageIds = new[] { first, second }, operationKey = "mcp:wa-two", fileAs = "image", expectedVersion = 1 }, "exactly one message"),
            (new { caseId, messageIds = new[] { first }, operationKey = "mcp:wa-noversion", fileAs = "image" }, "need expectedVersion"),
            (new { caseId, messageIds = new[] { first }, operationKey = "mcp:wa-shape", fileAs = "video", expectedVersion = 1 }, "image or document"),
            (new { caseId, messageIds = new[] { first }, operationKey = "mcp:wa-both", openQuery = true, recordChase = true, expectedVersion = 1 }, "at most one of"),
            (new { caseId, messageIds = new[] { first }, operationKey = "mcp:wa-chase", recordChase = true, expectedVersion = 1 }, "chaseRecipient and chaseOutcome"),
            (new { caseId, messageIds = new[] { first }, operationKey = "mcp:wa-query-nocat", openQuery = true }, "categoryType is required"),
            (new { caseId, messageIds = new[] { first }, operationKey = "mcp:wa-query-badcat", openQuery = true, queryCategoryType = "ClientQuery", queryCategory = "Consistency" }, "not allowed")
        };
        var id = 1;
        foreach (var (arguments, sentence) in refusals)
        {
            using var response = await PostMcpAsync(client, token, ToolCallPayload(id++, "pegasus_whatsapp_link_case", arguments));
            Assert.Contains(sentence, await RefusalAsync(response), StringComparison.Ordinal);
        }

        using (var unknown = await PostMcpAsync(client, token, ToolCallPayload(id++, "pegasus_whatsapp_link_case", new
        {
            caseId, messageIds = new[] { Guid.NewGuid() }, operationKey = "mcp:wa-unknown"
        })))
        {
            Assert.Contains("A message was not found.", await RefusalAsync(unknown), StringComparison.Ordinal);
        }

        using (var noDecision = await PostMcpAsync(client, token, ToolCallPayload(id++, "pegasus_whatsapp_mark_no_case", new
        {
            messageIds = new[] { first }, decision = "Dismissed", operationKey = "mcp:wa-bad-decision"
        })))
        {
            Assert.Contains("NoCaseNeeded or PrePegasusCase", await RefusalAsync(noDecision), StringComparison.Ordinal);
        }

        Assert.Equal(0, await (await factory.DatabaseAsync).ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppMessageCaseLinks"));
    }

    /// <summary>
    /// Filing a message's file holds the Case before the message is linked: an older Case version
    /// and an unknown Case are refused with nothing linked, and the current version links and files.
    /// </summary>
    [Fact]
    public async Task FilingAtAnOlderCaseVersionIsRefusedWithNothingLinked()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        await SeedMessagesAsync(mcpFactory);
        await StageFileAsync(mcpFactory, "m-file", "A repairer's note."u8.ToArray());
        var message = await MessageIdAsync(factory, "m-file");
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.WhatsAppScope);
        var read = await GetWorkflowVersionAsync(mcpFactory, caseId);
        await (await factory.DatabaseAsync).ExecuteAsync(
            $"UPDATE CaseWorkflows SET Version = Version + 1 WHERE CaseId = '{caseId:D}'");
        string File(int id, Guid target, long version, string operationKey) =>
            ToolCallPayload(id, "pegasus_whatsapp_link_case", new
            {
                caseId = target, messageIds = new[] { message }, operationKey, fileAs = "document", expectedVersion = version
            });

        using (var stale = await PostMcpAsync(client, token, File(1, caseId, read, "mcp:wa-file-older")))
        {
            Assert.Contains("the case changed since it was read", await RefusalAsync(stale), StringComparison.Ordinal);
        }
        using (var unknown = await PostMcpAsync(client, token, File(2, Guid.NewGuid(), 0, "mcp:wa-file-unknown")))
        {
            Assert.Contains("The case was not found.", await RefusalAsync(unknown), StringComparison.Ordinal);
        }
        Assert.Equal(0, await (await factory.DatabaseAsync).ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppMessageCaseLinks"));
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseWorkflows WHERE CaseId = '{caseId:D}' AND EditLeaseHolderKind IS NULL"));

        // A token from an earlier edit cannot accept a link while somebody else holds the Case.
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            var leases = scope.ServiceProvider.GetRequiredService<CaseEditLeases>();
            var automation = ActionActor.Automation(ClientId);
            var ended = await leases.ClaimAsync(new(caseId, read + 1, automation, "mcp:wa-before"), CancellationToken.None);
            await leases.ReleaseAsync(new(caseId, automation, "mcp:wa-end", ended.Token), CancellationToken.None);
            var colleague = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
            var held = await leases.ClaimAsync(new(caseId, read + 1, colleague, "wa-colleague"), CancellationToken.None);
            using var refused = await PostMcpAsync(client, token, ToolCallPayload(10, "pegasus_whatsapp_link_case", new
            {
                caseId, messageIds = new[] { message }, operationKey = "mcp:wa-file-ended", fileAs = "document",
                expectedVersion = read + 1, editLeaseToken = ended.Token
            }));
            Assert.NotEmpty(await RefusalAsync(refused));
            Assert.Equal(0, await (await factory.DatabaseAsync).ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppMessageCaseLinks"));
            Assert.Equal(0, await (await factory.DatabaseAsync).ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppCaseLinkReplays"));
            await leases.ReleaseAsync(new(caseId, colleague, "wa-colleague-end", held.Token), CancellationToken.None);
        }

        using (var filed = await PostMcpAsync(client, token, File(3, caseId, read + 1, "mcp:wa-file-current")))
        {
            var structured = await ReadStructuredContentAsync(filed);
            Assert.Equal(1, structured.GetProperty("linked").GetInt32());
            Assert.Equal("file_document", structured.GetProperty("followOn").GetString());
            Assert.False(structured.GetProperty("alreadyDone").GetBoolean());
            Assert.False(structured.GetProperty("isReplay").GetBoolean());
        }
        using (var repeated = await PostMcpAsync(client, token, File(4, caseId, read + 1, "mcp:wa-file-current")))
        {
            var structured = await ReadStructuredContentAsync(repeated);
            Assert.True(structured.GetProperty("isReplay").GetBoolean());
            Assert.True(structured.GetProperty("alreadyDone").GetBoolean());
        }
        using (var changed = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_whatsapp_link_case", new
        {
            caseId, messageIds = new[] { message }, operationKey = "mcp:wa-file-current", fileAs = "image", expectedVersion = read + 1
        })))
        {
            Assert.NotEmpty(await RefusalAsync(changed));
        }
        using (var changedToPlain = await PostMcpAsync(client, token, ToolCallPayload(6, "pegasus_whatsapp_link_case", new
        {
            caseId, messageIds = new[] { message }, operationKey = "mcp:wa-file-current"
        })))
            Assert.NotEmpty(await RefusalAsync(changedToPlain));

        using (var plain = await PostMcpAsync(client, token, ToolCallPayload(7, "pegasus_whatsapp_link_case", new
        {
            caseId, messageIds = new[] { message }, operationKey = "mcp:wa-plain-first"
        })))
            _ = await ReadStructuredContentAsync(plain);
        using (var plainReplay = await PostMcpAsync(client, token, ToolCallPayload(9, "pegasus_whatsapp_link_case", new
        {
            caseId, messageIds = new[] { message }, operationKey = "mcp:wa-plain-first"
        })))
            Assert.True((await ReadStructuredContentAsync(plainReplay)).GetProperty("isReplay").GetBoolean());
        using (var changedToFile = await PostMcpAsync(client, token, File(8, caseId, read + 1, "mcp:wa-plain-first")))
            Assert.NotEmpty(await RefusalAsync(changedToFile));
    }

    [Fact]
    public async Task APartialWhatsAppLinkFinishesFilingAtTheCurrentCaseVersion()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        await SeedMessagesAsync(mcpFactory);
        await StageFileAsync(mcpFactory, "m-pending", "A repairer's note."u8.ToArray());
        var messageId = await MessageIdAsync(factory, "m-pending");
        string stagedKey;
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        await using (var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync())
        {
            var message = await db.Set<RetainedWhatsAppMessageEntity>().SingleAsync(item => item.Id == messageId);
            stagedKey = message.StagedBlobKey!;
            message.StagedBlobKey = null;
            await db.SaveChangesAsync();
        }

        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, $"{AllScopes} {AutomationMcp.WhatsAppScope}");
        var version = await GetWorkflowVersionAsync(mcpFactory, caseId);
        var lease = await BeginEditAsync(client, token, caseId, version, rpcId: 80);
        var request = new { caseId, messageIds = new[] { messageId }, operationKey = "mcp:wa-partial", fileAs = "document", expectedVersion = version, editLeaseToken = lease.LeaseToken };
        using (var first = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_whatsapp_link_case", request)))
            Assert.NotEmpty(await RefusalAsync(first));

        using (var end = await PostMcpAsync(client, token, ToolCallPayload(81, "pegasus_edit_end", new
        {
            recordKind = "Case", recordId = caseId, operationKey = "mcp:wa-partial-end", editLeaseToken = lease.LeaseToken
        })))
            _ = await ReadStructuredContentAsync(end);

        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        await using (var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync())
        {
            var message = await db.Set<RetainedWhatsAppMessageEntity>().SingleAsync(item => item.Id == messageId);
            message.StagedBlobKey = stagedKey;
            await db.SaveChangesAsync();
        }
        await (await factory.DatabaseAsync).ExecuteAsync(
            $"UPDATE CaseWorkflows SET Version = Version + 1 WHERE CaseId = '{caseId:D}'");

        using (var retry = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_whatsapp_link_case", request)))
        {
            var completed = await ReadStructuredContentAsync(retry);
            Assert.False(completed.GetProperty("isReplay").GetBoolean());
            Assert.False(completed.GetProperty("alreadyDone").GetBoolean());
            Assert.Equal("file_document", completed.GetProperty("followOn").GetString());
        }
        using (var replay = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_whatsapp_link_case", request)))
            Assert.True((await ReadStructuredContentAsync(replay)).GetProperty("isReplay").GetBoolean());
    }

    [Fact]
    public async Task PlainLinkReplayDistinguishesRevokedFromUnlinked()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var host = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(host);
        await SeedMessagesAsync(host);
        var linkedId = await MessageIdAsync(factory, "m-1");
        var revokedId = await MessageIdAsync(factory, "m-2");
        await using (var scope = host.Services.CreateAsyncScope())
        await using (var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync())
        {
            var message = await db.Set<RetainedWhatsAppMessageEntity>().SingleAsync(item => item.Id == revokedId);
            message.RevokedAtUtc = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }
        using var client = host.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.WhatsAppScope);
        var request = new { caseId, messageIds = new[] { linkedId, revokedId }, operationKey = "mcp:wa-revoked-replay" };
        using (var first = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_whatsapp_link_case", request)))
        {
            var answer = await ReadStructuredContentAsync(first);
            Assert.Equal("revoked", answer.GetProperty("messages")[1].GetProperty("outcome").GetString());
        }
        using (var repeat = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_whatsapp_link_case", request)))
        {
            var answer = await ReadStructuredContentAsync(repeat);
            Assert.Equal("already_linked", answer.GetProperty("messages")[0].GetProperty("outcome").GetString());
            Assert.Equal("revoked", answer.GetProperty("messages")[1].GetProperty("outcome").GetString());
        }
        using (var unlink = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_whatsapp_unlink_case", new
        {
            caseId, messageId = linkedId, operationKey = "mcp:wa-revoked-unlink", reason = "Wrong Case."
        })))
            _ = await ReadStructuredContentAsync(unlink);
        using var afterUnlink = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_whatsapp_link_case", request));
        var replay = await ReadStructuredContentAsync(afterUnlink);
        Assert.Equal("was_unlinked", replay.GetProperty("messages")[0].GetProperty("outcome").GetString());
        Assert.Equal("revoked", replay.GetProperty("messages")[1].GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task WhatsAppChaseRepeatDoesNotRecordAnotherChase()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var host = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(host);
        await SeedMessagesAsync(host);
        var messageId = await MessageIdAsync(factory, "m-1");
        await using (var scope = host.Services.CreateAsyncScope())
        await using (var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync())
        {
            var message = await db.Set<RetainedWhatsAppMessageEntity>().SingleAsync(item => item.Id == messageId);
            message.FromMe = true;
            var due = await db.CaseDueWork.SingleAsync(item => item.CaseId == caseId);
            due.MissingMaterialReason = "Waiting for images";
            due.State = nameof(CaseDueWorkState.Scheduled);
            await db.SaveChangesAsync();
        }
        using var client = host.CreateClient();
        var token = await RequestTokenAsync(client, $"{AllScopes} {AutomationMcp.WhatsAppScope}");
        var version = await GetWorkflowVersionAsync(host, caseId);
        var request = new { caseId, messageIds = new[] { messageId }, operationKey = "mcp:wa-chase-replay",
            recordChase = true, chaseRecipient = "Garage", chaseOutcome = "Spoke to the garage", expectedVersion = version };
        using (var first = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_whatsapp_link_case", request)))
            Assert.False((await ReadStructuredContentAsync(first)).GetProperty("isReplay").GetBoolean());
        using (var repeat = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_whatsapp_link_case", request)))
            Assert.True((await ReadStructuredContentAsync(repeat)).GetProperty("isReplay").GetBoolean());
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseManualChases WHERE CaseId = '{caseId:D}'"));
    }

    /// <summary>
    /// A link that opened a query answers its repeat from its record once staff have ended the
    /// link, whether the call made the link or found it standing: nothing is linked or opened again.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARepeatedLinkThatOpenedAQueryIsAnsweredFromItsRecordAfterAnUnlink(bool alreadyLinked)
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var host = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(host);
        await SeedMessagesAsync(host);
        var messageId = await MessageIdAsync(factory, "m-1");
        var database = await factory.DatabaseAsync;
        await database.ExecuteAsync(
            $"UPDATE CaseWorkflows SET State = '{nameof(CaseLifecycleState.ReportSent)}' WHERE CaseId = '{caseId:D}'");
        using var client = host.CreateClient();
        var token = await RequestTokenAsync(client, $"{AllScopes} {AutomationMcp.WhatsAppScope}");
        if (alreadyLinked)
        {
            using var link = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_whatsapp_link_case", new
            {
                caseId, messageIds = new[] { messageId }, operationKey = "mcp:wa-query-linked-before"
            }));
            _ = await ReadStructuredContentAsync(link);
        }

        var request = new
        {
            caseId, messageIds = new[] { messageId }, operationKey = "mcp:wa-query-replay",
            openQuery = true, queryDetails = "When will the report be ready?",
            queryCategoryType = nameof(CaseQueryCategoryType.Miscellaneous)
        };
        Guid queryId;
        using (var first = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_whatsapp_link_case", request)))
        {
            var answer = await ReadStructuredContentAsync(first);
            Assert.False(answer.GetProperty("isReplay").GetBoolean());
            Assert.Equal("query", answer.GetProperty("followOn").GetString());
            queryId = answer.GetProperty("queryId").GetGuid();
        }

        async Task AssertRepeatAsync(int rpcId, string outcome)
        {
            using var repeat = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_whatsapp_link_case", request));
            var answer = await ReadStructuredContentAsync(repeat);
            Assert.True(answer.GetProperty("isReplay").GetBoolean());
            Assert.Equal("query", answer.GetProperty("followOn").GetString());
            Assert.Equal(queryId, answer.GetProperty("queryId").GetGuid());
            Assert.Equal(outcome, answer.GetProperty("messages")[0].GetProperty("outcome").GetString());
        }

        await AssertRepeatAsync(3, "already_linked");
        using (var unlink = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_whatsapp_unlink_case", new
        {
            caseId, messageId, operationKey = "mcp:wa-query-unlink", reason = "Wrong Case."
        })))
            _ = await ReadStructuredContentAsync(unlink);
        await AssertRepeatAsync(5, "was_unlinked");

        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM WhatsAppMessageCaseLinks WHERE MessageId = '{messageId:D}'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseQueries WHERE CaseId = '{caseId:D}'"));
    }

    /// <summary>A link that filed its message's file names that Case file to its repeat after staff have ended the link.</summary>
    [Fact]
    public async Task ARepeatedLinkThatFiledAFileNamesTheFileAfterAnUnlink()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var host = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(host);
        await SeedMessagesAsync(host);
        await StageFileAsync(host, "m-filed", "A repairer's note."u8.ToArray());
        var messageId = await MessageIdAsync(factory, "m-filed");
        using var client = host.CreateClient();
        var token = await RequestTokenAsync(client, $"{AllScopes} {AutomationMcp.WhatsAppScope}");
        var request = new
        {
            caseId, messageIds = new[] { messageId }, operationKey = "mcp:wa-filed-replay", fileAs = "document",
            expectedVersion = await GetWorkflowVersionAsync(host, caseId)
        };
        Guid occurrenceId;
        using (var first = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_whatsapp_link_case", request)))
        {
            var answer = await ReadStructuredContentAsync(first);
            Assert.False(answer.GetProperty("isReplay").GetBoolean());
            occurrenceId = answer.GetProperty("documentOccurrenceId").GetGuid();
        }
        using (var unlink = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_whatsapp_unlink_case", new
        {
            caseId, messageId, operationKey = "mcp:wa-filed-unlink", reason = "Wrong Case."
        })))
            _ = await ReadStructuredContentAsync(unlink);

        using var repeat = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_whatsapp_link_case", request));
        var replay = await ReadStructuredContentAsync(repeat);
        Assert.True(replay.GetProperty("isReplay").GetBoolean());
        Assert.Equal("file_document", replay.GetProperty("followOn").GetString());
        Assert.Equal(occurrenceId, replay.GetProperty("documentOccurrenceId").GetGuid());
        Assert.Equal("was_unlinked", replay.GetProperty("messages")[0].GetProperty("outcome").GetString());
    }

    private static async Task SeedMessagesAsync(WebApplicationFactory<Program> factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IWhatsAppStore>().ApplyBatchAsync("default",
            new(
                Guid.NewGuid(), false, At,
                new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 1, 0, 0, 0, null, false, At, 1),
                null,
                [
                    new WhatsAppChatInput(ContactChat, "A garage", false, null, null, null, null, null, false, At, 0, 0, null, false, false),
                    new WhatsAppChatInput(OtherChat, "Other garage", false, null, null, null, null, null, false, At, 0, 0, null, false, false)
                ],
                null,
                [
                    Message("m-1", ContactChat, At, "First"),
                    Message("m-2", ContactChat, At.AddMinutes(1), "Second plate AB12"),
                    Message("m-3", ContactChat, At.AddMinutes(2), "Third"),
                    Message("m-other", OtherChat, At.AddMinutes(3), "Elsewhere")
                ],
                null,
                null,
                null),
            WhatsAppOwnNumbers.None,
            At,
            CancellationToken.None);
    }

    /// <summary>The messages' retention moved to a day ago, so the rule's look-back has passed for them.</summary>
    private static async Task BackDateRetentionAsync(IntakeWebApplicationFactory factory, params string[] providerMessageIds)
    {
        var database = await factory.DatabaseAsync;
        await database.ExecuteAsync(
            $"UPDATE RetainedWhatsAppMessages SET RetainedAtUtc = '{DateTimeOffset.UtcNow.AddDays(-1):O}' WHERE ProviderMessageId IN ({string.Join(", ", providerMessageIds.Select(id => $"N'{id}'"))})");
    }

    private static WhatsAppMessageInput Message(string id, string chatJid, DateTimeOffset at, string? body) =>
        new(
            id, null, chatJid, false, null, null, null, at, "chat", null, null, false, body, null, null,
            null, null, null, false, null, null, null, null, null, null, null, null, null);

    private static async Task StageFileAsync(
        WebApplicationFactory<Program> factory,
        string providerMessageId,
        byte[] content,
        string fileName = "note.txt",
        string mediaType = "text/plain")
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var sha = Convert.ToHexString(SHA256.HashData(content));
        var store = scope.ServiceProvider.GetRequiredService<IWhatsAppStore>();
        await store.ApplyBatchAsync("default",
            new(
                Guid.NewGuid(), false, At,
                new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 1, 0, 0, 0, null, false, At, 1),
                null,
                [new WhatsAppChatInput(ContactChat, "A garage", false, null, null, null, null, null, false, At, 0, 0, null, false, false)],
                null,
                [
                    new(
                        providerMessageId, null, ContactChat, false, null, null, null, At.AddMinutes(5), "document", null, null, false,
                        null, null, fileName, mediaType, content.Length, sha, true, null, null, null, null, null, null, null, null, null)
                ],
                null,
                null,
                null),
            WhatsAppOwnNumbers.None,
            At,
            CancellationToken.None);
        var key = await scope.ServiceProvider.GetRequiredService<IWhatsAppMediaStaging>()
            .StoreAsync(sha, content, mediaType, CancellationToken.None);
        Assert.True(await store.RecordStagedMediaAsync("default", providerMessageId, key, sha, 1, At, CancellationToken.None));
    }

    private static async Task<Guid> MessageIdAsync(IntakeWebApplicationFactory factory, string providerMessageId) =>
        await (await factory.DatabaseAsync).ScalarAsync<Guid>(
            $"SELECT Id FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'{providerMessageId}'");

    private static async Task<int> CountHistoryAsync(IntakeWebApplicationFactory factory, string tool, string outcome) =>
        await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"""
            SELECT COUNT(*) FROM ActionHistory
            WHERE AggregateType = N'automation_mcp'
              AND EventKind = N'{tool}'
              AND ActorKind = N'Automation'
              AND Outcome = N'{outcome}'
            """);

    /// <summary>A refused call's own sentence, as the content blocks carry it.</summary>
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
}
