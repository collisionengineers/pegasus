using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Pegasus.Web.Mcp;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The classifier's run record as the WhatsApp classifier sends it, as
/// checked-in JSON under <c>Fixtures/Automation/whatsapp-classifier</c>: the
/// tool's real answers to an open and a close over /mcp, with identifiers and
/// times as placeholders, so a change to the shape fails here and the sibling
/// agent's tests read the same file instead of a hand-written mock. With
/// <c>PEGASUS_UPDATE_WIRE_FIXTURES=1</c> the test writes it instead.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed partial class AutomationClassifierRunWireFixtureTests
{
    // Relaxed escaping, so the placeholders read as <guid:1> in the checked-in file.
    private static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    [GeneratedRegex("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GuidShape();

    [GeneratedRegex("^\\d{4}-\\d{2}-\\d{2}T\\d{2}:\\d{2}", RegexOptions.CultureInvariant)]
    private static partial Regex TimestampShape();

    [Fact]
    public async Task TheRunRecordAnswersInTheCheckedInShape()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.WhatsAppScope);
        var runId = Guid.NewGuid();
        var message = Guid.NewGuid();

        async Task<JsonNode> RecordAsync(string stage, object? result)
        {
            using var response = await PostMcpAsync(client, token, ToolCallPayload(stage == "open" ? 1 : 2, "pegasus_classifier_run_record", new
            {
                runId,
                stage,
                operationKey = $"mcp:run-{stage}:fixture",
                facts = new { dryRun = false, model = "claude-sonnet-5-5", batch = 20, scanPages = 10, maxBudgetUsd = 2, agentVersion = "1.0.0", source = "whatsapp" },
                result
            }));
            return JsonNode.Parse((await ReadStructuredContentAsync(response)).GetRawText())!;
        }

        var answer = new JsonObject
        {
            ["open"] = await RecordAsync("open", null),
            ["close"] = await RecordAsync("close", new
            {
                outcome = "success",
                eligible = 1,
                awaitingDecision = 0,
                candidatesHidden = false,
                hiddenRuns = 0,
                verdicts = 1,
                failed = 0,
                deferred = 0,
                turns = 4,
                costUsd = 0.1,
                durationMs = 1000,
                items = new[]
                {
                    new { messageId = message, action = "marked", category = "NoCaseNeeded", reason = "Chatter.", refusal = (string?)null, at = "2031-05-06T10:31:00Z" }
                }
            })
        };

        var expected = Normalise(answer, new Dictionary<string, string>()).ToJsonString(Indented) + "\n";
        var path = Path.Combine(FixtureDirectory(), "classifier-run-record.json");
        if (string.Equals(Environment.GetEnvironmentVariable("PEGASUS_UPDATE_WIRE_FIXTURES"), "1", StringComparison.Ordinal))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, expected);
            return;
        }

        var actual = File.Exists(path) ? (await File.ReadAllTextAsync(path)).Replace("\r\n", "\n", StringComparison.Ordinal) : null;
        Assert.True(
            actual is not null && string.Equals(actual, expected, StringComparison.Ordinal),
            "classifier-run-record.json differs from the tool's answer. To rewrite it, run this test with PEGASUS_UPDATE_WIRE_FIXTURES=1.\n"
            + $"--- checked in ---\n{actual}\n--- the tool's answer ---\n{expected}");
    }

    private static JsonNode Normalise(JsonNode node, Dictionary<string, string> identifiers)
    {
        if (node is JsonObject objectNode)
        {
            var copy = new JsonObject();
            foreach (var (property, child) in objectNode)
            {
                copy[property] = child is null ? null : Normalise(child, identifiers);
            }

            return copy;
        }

        if (node is JsonArray arrayNode)
        {
            var copy = new JsonArray();
            foreach (var item in arrayNode)
            {
                copy.Add(item is null ? null : Normalise(item, identifiers));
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
        }

        return node.DeepClone();
    }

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
}
