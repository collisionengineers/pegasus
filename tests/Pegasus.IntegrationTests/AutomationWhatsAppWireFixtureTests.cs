using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.WhatsApp;
using Pegasus.Web.Mcp;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The wire the WhatsApp classifier reads and writes, as checked-in JSON under
/// <c>Fixtures/Automation/whatsapp-classifier</c>: each tool's real answer over
/// /mcp, with identifiers, times, references and bulk content as placeholders,
/// so a change to a shape fails here and the sibling agent's tests read the same
/// files instead of hand-written mocks. With
/// <c>PEGASUS_UPDATE_WIRE_FIXTURES=1</c> the test writes the files instead.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed partial class AutomationWhatsAppWireFixtureTests
{
    private const string ContactChatJid = "447700900301@s.whatsapp.net";
    private static readonly DateTimeOffset At = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
    // Relaxed escaping, so the placeholders read as <guid:1> in the checked-in files.
    private static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    [GeneratedRegex("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GuidShape();

    [GeneratedRegex("^\\d{4}-\\d{2}-\\d{2}T\\d{2}:\\d{2}", RegexOptions.CultureInvariant)]
    private static partial Regex TimestampShape();

    [GeneratedRegex("^(a\\.|t\\.)?[A-Z]{2,6}\\d{5,}$", RegexOptions.CultureInvariant)]
    private static partial Regex ReferenceShape();

    [Fact]
    public async Task TheWhatsAppToolsAnswerInTheCheckedInShapes()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        await SeedMessagesAsync(mcpFactory);
        // Distinct times: the lists order ties by message id, which is new every run.
        await StageFileAsync(mcpFactory, "m-file", "note.txt", "text/plain", "Plate AB12 CDE seen on the left rear."u8.ToArray(), At.AddMinutes(5));
        await StageFileAsync(mcpFactory, "m-pdf", "estimate.pdf", "application/pdf", AudatexEstimateFixture.Build(), At.AddMinutes(6));
        var database = await factory.DatabaseAsync;
        await database.ExecuteAsync(
            $"UPDATE RetainedWhatsAppMessages SET RetainedAtUtc = '{DateTimeOffset.UtcNow.AddDays(-1):O}'");
        var chatId = await database.ScalarAsync<Guid>($"SELECT Id FROM WhatsAppChats WHERE ChatJid = N'{ContactChatJid}'");
        var first = await MessageIdAsync(factory, "m-1");
        var second = await MessageIdAsync(factory, "m-2");
        var third = await MessageIdAsync(factory, "m-3");
        var fileMessage = await MessageIdAsync(factory, "m-file");
        var pdfMessage = await MessageIdAsync(factory, "m-pdf");
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, $"{AutomationMcp.WhatsAppScope} {AutomationMcp.CasesScope}");
        var call = 0;

        async Task<JsonNode> StructuredAsync(string tool, object arguments)
        {
            using var response = await PostMcpAsync(client, token, ToolCallPayload(++call, tool, arguments));
            return JsonNode.Parse((await ReadStructuredContentAsync(response)).GetRawText())!;
        }

        async Task<JsonNode> WholeAsync(string tool, object arguments)
        {
            using var response = await PostMcpAsync(client, token, ToolCallPayload(++call, tool, arguments));
            var (content, structured) = await ReadToolResultAsync(response);
            return new JsonObject { ["content"] = JsonNode.Parse(content.GetRawText()), ["structuredContent"] = JsonNode.Parse(structured.GetRawText()) };
        }

        var files = new Dictionary<string, JsonNode>
        {
            ["message-list-undecided.json"] = await StructuredAsync("pegasus_whatsapp_message_list", new { undecidedOnly = true }),
            ["message-window.json"] = await StructuredAsync("pegasus_whatsapp_message_window", new { messageId = second, before = 1, after = 1 }),
            ["chat-get.json"] = await StructuredAsync("pegasus_whatsapp_chat_get", new { chatId, take = 2 }),
            ["case-search.json"] = await StructuredAsync("pegasus_case_search", new { query = "QDOS", limit = 2 }),
            ["link-case.json"] = await StructuredAsync("pegasus_whatsapp_link_case", new
            {
                caseId,
                messageIds = new[] { first },
                operationKey = "mcp:wa-link-fixture",
                reason = "Repairer's photos.",
                eligibleOnly = true,
                expectedVersions = new[] { new { messageId = first, version = 1 } }
            }),
            ["mark-no-case.json"] = await StructuredAsync("pegasus_whatsapp_mark_no_case", new
            {
                messageIds = new[] { third },
                decision = "NoCaseNeeded",
                operationKey = "mcp:wa-mark-fixture",
                reason = "Chatter.",
                eligibleOnly = true,
                expectedVersions = new[] { new { messageId = third, version = 1 } }
            }),
            ["media-download.json"] = await WholeAsync("pegasus_whatsapp_media_download", new { messageId = fileMessage }),
            // The PDF writer stamps each build with its own document id and date, so its hash is run-dependent.
            ["media-download-pdf.json"] = await WholeAsync("pegasus_whatsapp_media_download", new { messageId = pdfMessage })
        };
        var runDependent = new HashSet<JsonNode> { files["media-download-pdf.json"] };

        var directory = FixtureDirectory();
        Directory.CreateDirectory(directory);
        var update = string.Equals(Environment.GetEnvironmentVariable("PEGASUS_UPDATE_WIRE_FIXTURES"), "1", StringComparison.Ordinal);
        var differences = new List<string>();
        foreach (var (name, node) in files)
        {
            var expected = Normalise(node, new Dictionary<string, string>(), runDependent.Contains(node)).ToJsonString(Indented) + "\n";
            var path = Path.Combine(directory, name);
            if (update)
            {
                await File.WriteAllTextAsync(path, expected);
                continue;
            }

            var actual = File.Exists(path) ? (await File.ReadAllTextAsync(path)).Replace("\r\n", "\n", StringComparison.Ordinal) : null;
            if (actual is null || !string.Equals(actual, expected, StringComparison.Ordinal))
            {
                differences.Add($"--- {name}: checked in ---\n{actual}\n--- {name}: the tool's answer ---\n{expected}");
            }
        }

        Assert.True(
            differences.Count == 0,
            "The checked-in wire fixtures differ from the tools' answers. To rewrite them, run this test with PEGASUS_UPDATE_WIRE_FIXTURES=1.\n"
            + string.Join("\n", differences));
    }

    /// <summary>
    /// The answer with what differs from run to run as placeholders: identifiers in
    /// order of first appearance, times, Case references, any text over 120
    /// characters by its length (page text, base64), the request's correlation
    /// id whatever its format, and, for a file whose bytes are built afresh
    /// each run, its hash.
    /// </summary>
    private static JsonNode Normalise(JsonNode node, Dictionary<string, string> identifiers, bool hashIsRunDependent)
    {
        if (node is JsonObject objectNode)
        {
            var copy = new JsonObject();
            foreach (var (property, child) in objectNode)
            {
                if (child is JsonValue named && named.GetValueKind() == JsonValueKind.String
                    && (property == "correlationId" || (hashIsRunDependent && property == "sha256")))
                {
                    Assert.False(string.IsNullOrEmpty(named.GetValue<string>()), $"{property} is present and not empty");
                    copy[property] = property == "correlationId" ? "<correlation>" : "<sha256>";
                    continue;
                }

                copy[property] = child is null ? null : Normalise(child, identifiers, hashIsRunDependent);
            }

            return copy;
        }

        if (node is JsonArray arrayNode)
        {
            var copy = new JsonArray();
            foreach (var item in arrayNode)
            {
                copy.Add(item is null ? null : Normalise(item, identifiers, hashIsRunDependent));
            }

            return copy;
        }

        if (node is JsonValue value && value.GetValueKind() == JsonValueKind.String)
        {
            var text = value.GetValue<string>();
            if (GuidShape().IsMatch(text))
            {
                if (!identifiers.TryGetValue(text, out var placeholder))
                {
                    placeholder = $"<guid:{identifiers.Count + 1}>";
                    identifiers[text] = placeholder;
                }

                return JsonValue.Create(placeholder)!;
            }

            if (TimestampShape().IsMatch(text))
            {
                return JsonValue.Create("<timestamp>")!;
            }

            if (ReferenceShape().IsMatch(text))
            {
                return JsonValue.Create("<reference>")!;
            }

            // Page text, base64 pictures and other long content: its length is the shape.
            if (text.Length > 120)
            {
                return JsonValue.Create($"<text:{text.Length}>")!;
            }
        }

        return node.DeepClone();
    }

    /// <summary>The fixtures beside this project's other fixtures: tests/Pegasus.IntegrationTests/Fixtures/Automation/whatsapp-classifier.</summary>
    private static string FixtureDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Pegasus.slnx")))
        {
            directory = directory.Parent;
        }

        return Path.Combine(
            (directory ?? throw new InvalidOperationException("The repository root was not found.")).FullName,
            "tests", "Pegasus.IntegrationTests", "Fixtures", "Automation", "whatsapp-classifier");
    }

    private static async Task SeedMessagesAsync(WebApplicationFactory<Program> factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IWhatsAppStore>().ApplyBatchAsync(
            "default",
            new(
                Guid.NewGuid(), false, At,
                new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 1, 0, 0, 0, null, false, At, 1),
                null,
                [new WhatsAppChatInput(ContactChatJid, "A garage", false, null, null, null, null, null, false, At, 0, 0, null, false, false)],
                null,
                [
                    Message("m-1", At, "First"),
                    Message("m-2", At.AddMinutes(1), "Second plate AB12"),
                    Message("m-3", At.AddMinutes(2), "Third")
                ],
                null,
                null,
                null),
            WhatsAppOwnNumbers.None,
            At,
            CancellationToken.None);
    }

    private static WhatsAppMessageInput Message(string id, DateTimeOffset at, string? body) =>
        new(
            id, null, ContactChatJid, false, null, null, null, at, "chat", null, null, false, body, null, null,
            null, null, null, false, null, null, null, null, null, null, null, null, null);

    private static async Task StageFileAsync(
        WebApplicationFactory<Program> factory, string providerMessageId, string fileName, string mediaType, byte[] content, DateTimeOffset sentAt)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content));
        await scope.ServiceProvider.GetRequiredService<IWhatsAppStore>().ApplyBatchAsync(
            "default",
            new(
                Guid.NewGuid(), false, At,
                new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 1, 0, 0, 0, null, false, At, 1),
                null,
                [new WhatsAppChatInput(ContactChatJid, "A garage", false, null, null, null, null, null, false, At, 0, 0, null, false, false)],
                null,
                [
                    new(
                        providerMessageId, null, ContactChatJid, false, null, null, null, sentAt, "document", null, null, false,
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
        Assert.True(await scope.ServiceProvider.GetRequiredService<IWhatsAppStore>()
            .RecordStagedMediaAsync("default", providerMessageId, key, sha, content.Length, At, CancellationToken.None));
    }

    private static async Task<Guid> MessageIdAsync(IntakeWebApplicationFactory factory, string providerMessageId) =>
        await (await factory.DatabaseAsync).ScalarAsync<Guid>($"SELECT Id FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'{providerMessageId}'");
}
