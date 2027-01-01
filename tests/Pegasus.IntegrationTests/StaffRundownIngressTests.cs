using System.Text.Json;
using Pegasus.Core.Identity;
using Pegasus.Web.Mcp;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;
using static Pegasus.IntegrationTests.DesktopSignInTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The rundown tools over /mcp: a member of staff reads and records
/// the time their own last rundown covered up to, under the scope its source is
/// read under, and the Automation Actor, who is nobody's rundown, is refused.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class StaffRundownIngressTests
{
    private const string Mailbox = "instructions@collisionengineers.co.uk";

    [Fact]
    public async Task AConnectorRecordsTheTimeAndReadsItBackAndOnlyARefusalIsHistory()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var host = WithAutomationMcp(factory);
        using var connector = CreateConnector(host);
        var token = await ConnectorTokenAsync(
            host, connector, $"{AutomationMcp.MailScope} {AutomationMcp.WhatsAppScope}");

        DateTimeOffset windowEnd;
        using (var first = await PostMcpAsync(
            connector, token, ToolCallPayload(1, "pegasus_rundown_get", new { source = Mailbox })))
        {
            var structured = await ReadStructuredContentAsync(first);
            Assert.Equal(Mailbox, structured.GetProperty("source").GetString());
            Assert.Equal(JsonValueKind.Null, structured.GetProperty("coveredToUtc").ValueKind);
            Assert.Equal(JsonValueKind.Null, structured.GetProperty("recordedAtUtc").ValueKind);
            Assert.Equal(JsonValueKind.Null, structured.GetProperty("mailboxLastReadAtUtc").ValueKind);
            Assert.False(structured.GetProperty("mailboxReadFailed").GetBoolean());
            windowEnd = structured.GetProperty("windowEndUtc").GetDateTimeOffset();
            Assert.InRange(
                DateTimeOffset.UtcNow - windowEnd, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10));
        }

        static object Record(DateTimeOffset fromUtc, DateTimeOffset coveredToUtc) =>
            new { source = Mailbox, fromUtc, coveredToUtc, operationKey = "mcp:rundown-1" };

        using (var recorded = await PostMcpAsync(
            connector,
            token,
            ToolCallPayload(2, "pegasus_rundown_record", Record(windowEnd.AddDays(-1), windowEnd))))
        {
            var structured = await ReadStructuredContentAsync(recorded);
            Assert.True(structured.GetProperty("moved").GetBoolean());
            Assert.Equal(windowEnd, structured.GetProperty("coveredToUtc").GetDateTimeOffset());
        }

        // The same record again goes no further forward, so the stored time stands.
        using (var again = await PostMcpAsync(
            connector,
            token,
            ToolCallPayload(3, "pegasus_rundown_record", Record(windowEnd.AddDays(-1), windowEnd))))
        {
            var structured = await ReadStructuredContentAsync(again);
            Assert.False(structured.GetProperty("moved").GetBoolean());
            Assert.Equal(windowEnd, structured.GetProperty("coveredToUtc").GetDateTimeOffset());
        }

        using (var read = await PostMcpAsync(
            connector, token, ToolCallPayload(4, "pegasus_rundown_get", new { source = Mailbox })))
        {
            Assert.Equal(
                windowEnd,
                (await ReadStructuredContentAsync(read)).GetProperty("coveredToUtc").GetDateTimeOffset());
        }

        using (var whatsApp = await PostMcpAsync(
            connector, token, ToolCallPayload(5, "pegasus_rundown_get", new { source = "whatsapp" })))
        {
            Assert.Equal(
                JsonValueKind.Null,
                (await ReadStructuredContentAsync(whatsApp)).GetProperty("coveredToUtc").ValueKind);
        }

        Assert.Equal(0, await RundownHistoryAsync(factory));

        using (var tooLate = await PostMcpAsync(
            connector,
            token,
            ToolCallPayload(6, "pegasus_rundown_record", Record(windowEnd, DateTimeOffset.UtcNow))))
        {
            Assert.Contains("five minutes before now", await ReadErrorTextAsync(tooLate), StringComparison.Ordinal);
        }

        using (var unknown = await PostMcpAsync(
            connector, token, ToolCallPayload(7, "pegasus_rundown_get", new { source = "nobody@example.invalid" })))
        {
            Assert.Contains(
                "source is not whatsapp or a Receiving approved mailbox.",
                await ReadErrorTextAsync(unknown),
                StringComparison.Ordinal);
        }

        Assert.Equal(2, await RundownHistoryAsync(factory));
    }

    [Fact]
    public async Task EachSourceNeedsItsOwnScope()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var host = WithAutomationMcp(factory);
        using var connector = CreateConnector(host);
        var mailToken = await ConnectorTokenAsync(host, connector, AutomationMcp.MailScope);
        var whatsAppToken = await ConnectorTokenAsync(host, connector, AutomationMcp.WhatsAppScope);

        using (var denied = await PostMcpAsync(
            connector, mailToken, ToolCallPayload(1, "pegasus_rundown_get", new { source = "whatsapp" })))
        {
            await AssertScopeDeniedAsync(denied, AutomationMcp.WhatsAppScope);
        }

        using (var denied = await PostMcpAsync(
            connector, whatsAppToken, ToolCallPayload(2, "pegasus_rundown_get", new { source = Mailbox })))
        {
            await AssertScopeDeniedAsync(denied, AutomationMcp.MailScope);
        }

        using var allowed = await PostMcpAsync(
            connector, whatsAppToken, ToolCallPayload(3, "pegasus_rundown_get", new { source = "whatsapp" }));
        Assert.Equal(
            "whatsapp", (await ReadStructuredContentAsync(allowed)).GetProperty("source").GetString());
    }

    [Fact]
    public async Task TheAutomationActorHasNoRundown()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var host = WithAutomationMcp(factory);
        using var client = host.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.MailScope);
        var coveredToUtc = DateTimeOffset.UtcNow.AddHours(-1);

        using (var read = await PostMcpAsync(
            client, token, ToolCallPayload(1, "pegasus_rundown_get", new { source = Mailbox })))
        {
            Assert.Contains("not authorized", await ReadErrorTextAsync(read), StringComparison.Ordinal);
        }

        using (var record = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_rundown_record", new
        {
            source = Mailbox,
            fromUtc = coveredToUtc.AddDays(-1),
            coveredToUtc,
            operationKey = "mcp:rundown-automation"
        })))
        {
            Assert.Contains("not authorized", await ReadErrorTextAsync(record), StringComparison.Ordinal);
        }

        Assert.Equal(0, await (await factory.DatabaseAsync).ScalarAsync<int>("SELECT COUNT(*) FROM StaffRundowns"));
    }

    [Fact]
    public async Task ADesktopSignInsTimeIsThePersonsOwn()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var host = WithDesktopSignIn(factory);
        using var desktop = CreateConnector(host);
        var (staffId, token) = await SignedInStaffAsync(host, desktop, "rundown-person", StaffRole.User);
        var (_, colleagueToken) = await SignedInStaffAsync(host, desktop, "rundown-colleague", StaffRole.User);
        var coveredToUtc = DateTimeOffset.UtcNow.AddHours(-1);

        using (var recorded = await PostMcpAsync(desktop, token, ToolCallPayload(1, "pegasus_rundown_record", new
        {
            source = "whatsapp",
            fromUtc = coveredToUtc.AddDays(-1),
            coveredToUtc,
            operationKey = "mcp:rundown-desktop"
        })))
        {
            Assert.True((await ReadStructuredContentAsync(recorded)).GetProperty("moved").GetBoolean());
        }

        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"SELECT COUNT(*) FROM StaffRundowns WHERE StaffId = '{staffId:D}' AND Source = N'whatsapp'"));
        using var colleague = await PostMcpAsync(
            desktop, colleagueToken, ToolCallPayload(2, "pegasus_rundown_get", new { source = "whatsapp" }));
        Assert.Equal(
            JsonValueKind.Null,
            (await ReadStructuredContentAsync(colleague)).GetProperty("coveredToUtc").ValueKind);
    }

    private static async Task<int> RundownHistoryAsync(IntakeWebApplicationFactory factory) =>
        await (await factory.DatabaseAsync).ScalarAsync<int>(
            "SELECT COUNT(*) FROM ActionHistory WHERE EventKind LIKE N'pegasus[_]rundown[_]%'");
}
