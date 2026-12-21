using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Text.Json;
using Pegasus.Core.Identity;
using Pegasus.Core.Operations;
using Pegasus.Core.Reports;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The sending preparation reads of #2875's G7: what a send's dialogue starts with
/// for a report and for each mail send, and where a send operation got to.
/// Nothing is sent and no operation is changed.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class AutomationSendPreparationIngressTests
{
    private const string CasesOnly = "automation.cases";
    private const string CasesAndSend = "automation.cases automation.send";
    private const string Claims = "claims@collisionengineers.example";
    private const string Other = "chaser@collisionengineers.example";
    private const string Qdos = "QDOS";

    private static readonly ApprovedMailboxRouteScope[] Outgoing = [ApprovedMailboxRouteScope.Outgoing];

    [Fact]
    public async Task AReportsPlanAndSendersAreReadWithoutSending()
    {
        var mail = new RecordingStaffMailSend();
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithMailSend(factory, mail);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        var generationId = await AutomationCaseLifecycleIngressTests.SeedConfirmedAssessmentReportAsync(mcpFactory, caseId);
        await SetDefaultSenderAsync(mcpFactory, Claims);
        var caseVersion = await GetWorkflowVersionAsync(mcpFactory, caseId);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, CasesAndSend);
        var casesOnly = await RequestTokenAsync(client, CasesOnly);

        // The dialogue is the send's: a grant without Sending does not reach it.
        using (var refused = await PostMcpAsync(client, casesOnly, ToolCallPayload(1, "pegasus_send_prepare", new { mode = "report", caseId })))
        {
            await AssertScopeDeniedAsync(refused, "automation.send");
        }

        using (var prepared = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_send_prepare", new { mode = "report", caseId })))
        {
            var result = await ReadStructuredContentAsync(prepared);
            Assert.Equal("report", result.GetProperty("mode").GetString());
            Assert.Equal(caseId, result.GetProperty("caseId").GetGuid());
            Assert.Equal(caseVersion, result.GetProperty("caseVersion").GetInt64());
            Assert.Empty(result.GetProperty("attachments").EnumerateArray());
            Assert.True(result.GetProperty("acceptsTo").GetBoolean());
            Assert.True(result.GetProperty("acceptsCc").GetBoolean());
            Assert.Equal(JsonValueKind.Null, result.GetProperty("message").ValueKind);

            // From is a default, not a rule: the default sender is listed first, the other mailbox after it.
            var from = result.GetProperty("fromMailboxes").EnumerateArray().ToArray();
            Assert.Equal(2, from.Length);
            Assert.Equal(Claims, from[0].GetProperty("address").GetString());
            Assert.True(from[0].GetProperty("isDefault").GetBoolean());
            Assert.Equal(Other, from[1].GetProperty("address").GetString());
            Assert.False(from[1].GetProperty("isDefault").GetBoolean());
            Assert.False(string.IsNullOrWhiteSpace(result.GetProperty("subject").GetString()));

            // The plan is the page's, and the generation's one document can be sent.
            var report = result.GetProperty("report");
            Assert.Equal("current", report.GetProperty("work").GetString());
            Assert.Equal(generationId, report.GetProperty("generationId").GetGuid());
            Assert.Equal(1, report.GetProperty("generationVersion").GetInt64());
            Assert.True(report.GetProperty("sendable").GetBoolean());
            var document = Assert.Single(report.GetProperty("documents").EnumerateArray());
            Assert.Equal(nameof(CaseReportArtifactKind.AssessmentReport), document.GetProperty("kind").GetString());
            Assert.Equal("Stored", document.GetProperty("filing").GetString());
            foreach (var list in new[] { "to", "cc" })
            {
                _ = result.GetProperty(list).GetArrayLength();
            }

            foreach (var list in new[] { "requiredCompanions", "missingCompanions", "filedEstimates", "offeredFiles", "removed", "excluded", "warnings", "holds", "afterSendTasks" })
            {
                _ = report.GetProperty(list).GetArrayLength();
            }

            Assert.Equal(JsonValueKind.Null, result.GetProperty("messageId").ValueKind);
            Assert.Equal(JsonValueKind.Null, result.GetProperty("holdsOpenQuery").ValueKind);
        }

        foreach (var (arguments, refusal) in new (object, string)[]
        {
            (new { mode = "report", caseId, generationId = Guid.NewGuid() }, "The generation is not a report generation of this work."),
            (new { mode = "chaser", caseId, work = "current" }, "work and generationId apply to report."),
            (new { mode = "letter", caseId }, "The mode must be one of: report, chaser, reply, reply_all, forward, triage_reply."),
            (new { mode = "triage_reply", caseId }, "The Triage record was not found.")
        })
        {
            using var refused = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_send_prepare", arguments));
            Assert.Contains(refusal, await RefusalAsync(refused), StringComparison.Ordinal);
        }

        Assert.Empty(mail.Commands);
    }

    [Fact]
    public async Task EachMailSendsDialogueStartsAsItsComposerDoesAgainstTheCaseTheCallerNames()
    {
        var mail = new RecordingStaffMailSend();
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithMailSend(factory, mail);
        var caseA = await SeedAcceptedCaseAsync(mcpFactory);
        var caseB = await SeedAcceptedCaseAsync(mcpFactory);
        const long versionA = 7;
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<Pegasus.Infrastructure.Persistence.PegasusDbContext>>()
                .CreateDbContextAsync();
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE CaseWorkflows SET Version = {versionA} WHERE CaseId = {caseA}");
        }

        await SetDefaultSenderAsync(mcpFactory, Claims);

        // A message no Case holds, and a message of Case B that holds an open query on B.
        var unfiled = await AutomationSendIngressTests.SeedRetainedMessageAsync(mcpFactory, "mcp-send-prepare-unfiled", Claims);
        var caseBMessage = await AutomationSendIngressTests.SeedRetainedMessageAsync(mcpFactory, "mcp-send-prepare-b", Other);
        await AutomationSendIngressTests.OpenQueryOnMessageAsync(mcpFactory, caseB, caseBMessage);
        var versionB = await GetWorkflowVersionAsync(mcpFactory, caseB);

        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, CasesAndSend);
        var rpc = 0;

        // A chaser: the Case's senders and version; with no instruction e-mail to answer, the registration and claimant name the subject
        // and the chaser's template is the message, as Send chaser prefills them. The caller names To.
        using (var prepared = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_send_prepare", new { mode = "chaser", caseId = caseA })))
        {
            var result = await ReadStructuredContentAsync(prepared);
            Assert.Equal("chaser", result.GetProperty("mode").GetString());
            Assert.Equal(caseA, result.GetProperty("caseId").GetGuid());
            Assert.Equal(versionA, result.GetProperty("caseVersion").GetInt64());
            Assert.Equal(Claims, result.GetProperty("fromMailboxes").EnumerateArray().First().GetProperty("address").GetString());
            _ = result.GetProperty("to").GetArrayLength();
            _ = result.GetProperty("attachments").GetArrayLength();
            Assert.False(string.IsNullOrWhiteSpace(result.GetProperty("subject").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(result.GetProperty("message").GetString()));
            Assert.True(result.GetProperty("acceptsTo").GetBoolean());
            Assert.True(result.GetProperty("acceptsCc").GetBoolean());
            Assert.Equal(JsonValueKind.Null, result.GetProperty("report").ValueKind);
        }

        // A reply to a message no Case holds is filed against the Case the caller names, at that Case's version.
        using (var prepared = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_send_prepare", new { mode = "reply", caseId = caseA, messageId = unfiled })))
        {
            var result = await ReadStructuredContentAsync(prepared);
            Assert.Equal("reply", result.GetProperty("mode").GetString());
            Assert.Equal(caseA, result.GetProperty("caseId").GetGuid());
            Assert.Equal(versionA, result.GetProperty("caseVersion").GetInt64());
            Assert.Equal(unfiled, result.GetProperty("messageId").GetGuid());
            Assert.Single(result.GetProperty("to").EnumerateArray());
            Assert.Empty(result.GetProperty("cc").EnumerateArray());
            Assert.Equal("Re: The labour rate", result.GetProperty("subject").GetString());
            Assert.False(result.GetProperty("holdsOpenQuery").GetBoolean());
            Assert.False(result.GetProperty("acceptsTo").GetBoolean());
            Assert.False(result.GetProperty("acceptsCc").GetBoolean());

            // No mailbox holds the message and it has no Case, so no default is named.
            Assert.Equal(2, result.GetProperty("fromMailboxes").GetArrayLength());
        }

        // The open query asked about is the named Case's: Case A is asked, and the message's query is on B.
        using (var prepared = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_send_prepare", new { mode = "reply", caseId = caseA, messageId = caseBMessage })))
        {
            var result = await ReadStructuredContentAsync(prepared);
            Assert.Equal(versionA, result.GetProperty("caseVersion").GetInt64());
            Assert.False(result.GetProperty("holdsOpenQuery").GetBoolean());

            // The default sender follows the message's own Case.
            Assert.Equal(Claims, result.GetProperty("fromMailboxes").EnumerateArray().First().GetProperty("address").GetString());
        }

        using (var prepared = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_send_prepare", new { mode = "reply", caseId = caseB, messageId = caseBMessage })))
        {
            var result = await ReadStructuredContentAsync(prepared);
            Assert.Equal(versionB, result.GetProperty("caseVersion").GetInt64());
            Assert.Equal(caseBMessage, result.GetProperty("messageId").GetGuid());
            Assert.Single(result.GetProperty("to").EnumerateArray());
            Assert.Equal("Re: The labour rate", result.GetProperty("subject").GetString());
            Assert.True(result.GetProperty("holdsOpenQuery").GetBoolean());
        }

        // Reply all keeps the message's own address; the original's To is the sending mailbox's, and leaves.
        using (var prepared = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_send_prepare", new { mode = "reply_all", caseId = caseB, messageId = caseBMessage })))
        {
            var result = await ReadStructuredContentAsync(prepared);
            Assert.Single(result.GetProperty("to").EnumerateArray());
            Assert.Empty(result.GetProperty("cc").EnumerateArray());
            Assert.True(result.GetProperty("holdsOpenQuery").GetBoolean());
        }

        // Forward leaves the holding mailbox and shows only while it can send: none here can. The named Case gives the version.
        using (var prepared = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_send_prepare", new { mode = "forward", caseId = caseA, messageId = caseBMessage })))
        {
            var result = await ReadStructuredContentAsync(prepared);
            Assert.Equal(versionA, result.GetProperty("caseVersion").GetInt64());
            Assert.Empty(result.GetProperty("fromMailboxes").EnumerateArray());
            Assert.Equal("Fwd: The labour rate", result.GetProperty("subject").GetString());
            Assert.True(result.GetProperty("acceptsTo").GetBoolean());
            Assert.Equal(JsonValueKind.Null, result.GetProperty("message").ValueKind);
            Assert.Equal(caseBMessage, result.GetProperty("messageId").GetGuid());
            Assert.Equal(JsonValueKind.Null, result.GetProperty("holdsOpenQuery").ValueKind);
        }

        foreach (var (arguments, refusal) in new (object, string)[]
        {
            (new { mode = "reply", caseId = caseA }, "reply needs messageId."),
            (new { mode = "reply", caseId = caseA, messageId = Guid.NewGuid() }, "The retained message was not found."),
            (new { mode = "chaser", caseId = caseA, messageId = caseBMessage }, "chaser takes no messageId.")
        })
        {
            using var refused = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_send_prepare", arguments));
            Assert.Contains(refusal, await RefusalAsync(refused), StringComparison.Ordinal);
        }

        Assert.Empty(mail.Commands);
    }

    [Fact]
    public async Task ASendOperationIsReadByItsIdentifierAndNeverResent()
    {
        var mail = new RecordingStaffMailSend();
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithMailSend(factory, mail);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, CasesAndSend);
        var version = await GetWorkflowVersionAsync(mcpFactory, caseId);

        // A send made through the mail tool: its operation, read back, is Submitted and not yet sent.
        using (var sent = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_mail_send", new
        {
            mode = "chaser", caseId, expectedVersion = version, operationKey = "mcp:send-prepare-chaser",
            subject = "Images", body = "Please send the images.", to = new[] { "handler@principal.example" }, fromMailbox = Claims
        })))
        {
            var operationId = (await ReadStructuredContentAsync(sent)).GetProperty("operationId").GetGuid();
            using var status = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_send_status", new { operationId }));
            var result = await ReadStructuredContentAsync(status);
            Assert.Equal("Submitted", result.GetProperty("state").GetString());
            Assert.Equal("The provider accepted it; not yet sent", result.GetProperty("meaning").GetString());
            Assert.Equal(nameof(StaffMailPurpose.CaseChaser), result.GetProperty("purpose").GetString());
            Assert.Equal(caseId, result.GetProperty("contextId").GetGuid());
            Assert.Equal(JsonValueKind.Null, result.GetProperty("failureCode").ValueKind);
            Assert.Equal(JsonValueKind.Null, result.GetProperty("failureReason").ValueKind);
            Assert.False(result.GetProperty("maySendAgain").GetBoolean());
        }

        // A stop proved to be before the send: nothing was sent, and the same send may be made again at once.
        var stopped = mail.Seed(new StaffMailOperation(
            Guid.NewGuid(), StaffMailState.Failed, StaffMailAttemptStage.CreateDraft, 2, SeedUtcNow, null, null,
            StaffMailFailureCodes.PreSendFailed, mail.LastMailboxId, 3, new string('A', 64), null, null,
            StaffMailPurpose.CaseReport, caseId, 1, null));
        using (var status = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_send_status", new { operationId = stopped.Id })))
        {
            var result = await ReadStructuredContentAsync(status);
            Assert.Equal("Failed", result.GetProperty("state").GetString());
            Assert.Equal("Refused or stopped before the send; nothing was sent", result.GetProperty("meaning").GetString());
            Assert.Equal(nameof(StaffMailAttemptStage.CreateDraft), result.GetProperty("attemptStage").GetString());
            Assert.Equal(StaffMailFailureCodes.PreSendFailed, result.GetProperty("failureCode").GetString());
            Assert.Equal("Nothing was sent.", result.GetProperty("failureReason").GetString());
            Assert.True(result.GetProperty("maySendAgain").GetBoolean());
        }

        // An ambiguous answer: never resent; its key is replayed. The composer's words are a refused send's, so none.
        var unknown = mail.Seed(new StaffMailOperation(
            Guid.NewGuid(), StaffMailState.Unknown, StaffMailAttemptStage.Send, 4, SeedUtcNow, SeedUtcNow, null,
            "provider_outcome_unknown", mail.LastMailboxId, 3, new string('A', 64), SeedUtcNow, null,
            StaffMailPurpose.GeneralCorrespondence, caseId, 1, null));
        using (var status = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_send_status", new { operationId = unknown.Id })))
        {
            var result = await ReadStructuredContentAsync(status);
            Assert.Equal("Unknown", result.GetProperty("state").GetString());
            Assert.Equal("Ambiguous answer to the send itself (server error, 408, 429, time-out)", result.GetProperty("meaning").GetString());
            Assert.Equal(nameof(StaffMailAttemptStage.Send), result.GetProperty("attemptStage").GetString());
            Assert.Equal("provider_outcome_unknown", result.GetProperty("failureCode").GetString());
            Assert.Equal(JsonValueKind.Null, result.GetProperty("failureReason").ValueKind);
            Assert.False(result.GetProperty("maySendAgain").GetBoolean());
        }

        using (var missing = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_send_status", new { operationId = Guid.NewGuid() })))
        {
            Assert.Contains("The send operation was not found.", await RefusalAsync(missing), StringComparison.Ordinal);
        }

        Assert.Single(mail.Commands);
    }

    /// <summary>The test host with two Outgoing mailboxes and a staff send that records its operations.</summary>
    private static WebApplicationFactory<Program> WithMailSend(IntakeWebApplicationFactory factory, RecordingStaffMailSend mail)
    {
        ApprovedMailbox[] mailboxes =
        [
            Mailbox(Other),
            Mailbox(Claims)
        ];
        return WithAutomationMcp(factory).WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IStaffMailSend>();
                services.AddSingleton<IStaffMailSend>(mail);
                services.RemoveAll<IApprovedMailboxStore>();
                services.AddSingleton<IApprovedMailboxStore>(new FixedMailboxes(mailboxes));
            }));

        static ApprovedMailbox Mailbox(string address) => new(
            Guid.NewGuid(), address, Outgoing, "graph-mailbox", "inbox", "sent-items",
            IdentityIsBound: true, ActivatedAtUtc: SeedUtcNow, Version: 1, Generation: 3);
    }

    /// <summary>Makes the given address the seeded Principal's Send from, so it is its Cases' default sender.</summary>
    private static async Task SetDefaultSenderAsync(WebApplicationFactory<Program> factory, string address)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<Pegasus.Infrastructure.Persistence.PegasusDbContext>>()
            .CreateDbContextAsync();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE Principals SET SendFromMailbox = {address} WHERE Code = {Qdos}");
    }

    private sealed class FixedMailboxes(params ApprovedMailbox[] mailboxes) : IApprovedMailboxStore
    {
        public Task<IReadOnlyList<ApprovedMailbox>> ListAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ApprovedMailbox>>(mailboxes);

        public Task<ApprovedMailbox> UpdateAsync(UpdateApprovedMailboxRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> IsApprovedAsync(string mailboxAddress, ApprovedMailboxRouteScope routeScope, CancellationToken cancellationToken) =>
            Task.FromResult(mailboxes.Any(mailbox =>
                string.Equals(mailboxAddress, mailbox.Address, StringComparison.OrdinalIgnoreCase)
                && mailbox.RouteScopes.Contains(routeScope)));
    }

    /// <summary>A staff send that records each operation and answers each back by its identifier.</summary>
    private sealed class RecordingStaffMailSend : IStaffMailSend
    {
        private readonly Dictionary<Guid, StaffMailOperation> operations = [];
        private readonly List<StaffMailSendCommand> commands = [];

        /// <summary>The identifier of the mailbox the last send left from.</summary>
        public Guid LastMailboxId { get; private set; }

        public IReadOnlyList<StaffMailSendCommand> Commands => commands;

        public StaffMailOperation Seed(StaffMailOperation operation)
        {
            operations[operation.Id] = operation;
            return operation;
        }

        public Task<StaffMailOperation> SendAsync(StaffMailSendCommand command, CancellationToken cancellationToken)
        {
            commands.Add(command);
            LastMailboxId = command.ApprovedMailboxId;
            return Task.FromResult(Seed(new StaffMailOperation(
                Guid.NewGuid(), StaffMailState.Submitted, StaffMailAttemptStage.ObserveSent, 5, SeedUtcNow, SeedUtcNow, null, null,
                command.ApprovedMailboxId, command.ExpectedMailboxGeneration, new string('A', 64), null, null,
                command.Purpose, command.ContextId, 1, null)));
        }

        public Task<StaffMailOperation?> GetAsync(ActionActor actor, Guid operationId, CancellationToken cancellationToken) =>
            Task.FromResult(operations.GetValueOrDefault(operationId));

        public Task<StaffMailOperation?> GetLatestForOriginalAsync(ActionActor actor, Guid retainedMessageId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<StaffMailOperation> CancelAsync(ActionActor actor, Guid operationId, long expectedVersion, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    /// <summary>
    /// A refused call's own words, decoded.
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
}
