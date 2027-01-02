using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Presentation;
using Pegasus.Web.Mcp;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// MCP-05 caller evidence: the classified-email workspace through the gated
/// /mcp host — the same Core queries and correction command as the staff mail
/// pages, behind the automation.mail scope. Ingress gate/token/inventory
/// stays in <see cref="AutomationMcpIngressTests"/>; the staff pages
/// themselves are covered by <see cref="MailWorkspaceWebTests"/>.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class AutomationMailIngressTests
{
    private static readonly DateTimeOffset NowUtc = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);

    private const string MailboxId = "instructions";
    private const string MailboxAddress = "instructions@collisionengineers.co.uk";

    /// <summary>
    /// The two read-only old-system lookups sit in automation.mail,
    /// refuse a token without it, refuse a blank term before any source is
    /// asked, and report a source this host has not composed as unavailable
    /// rather than as nothing found.
    /// </summary>
    [Fact]
    public async Task TheOldSystemLookupsAreMailScopeReadsThatReportAnUncomposedSourceUnavailable()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        using var client = mcpFactory.CreateClient();

        var casesOnlyToken = await RequestTokenAsync(client, "automation.cases");
        using (var denied = await PostMcpAsync(
            client,
            casesOnlyToken,
            ToolCallPayload(1, "pegasus_mail_mailbox_search", new { query = "QDOS26070" })))
        {
            await AssertScopeDeniedAsync(denied, AutomationMcp.MailScope);
        }
        using (var denied = await PostMcpAsync(
            client,
            casesOnlyToken,
            ToolCallPayload(2, "pegasus_old_system_folder_search", new { query = "QDOS26070" })))
        {
            await AssertScopeDeniedAsync(denied, AutomationMcp.MailScope);
        }

        var token = await RequestTokenAsync(client, AllScopes);
        using (var response = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(3, "pegasus_mail_mailbox_search", new { query = " QDOS26070 ", pageSize = 10 })))
        {
            var structured = await ReadStructuredContentAsync(response);
            Assert.Equal("QDOS26070", structured.GetProperty("query").GetString());
            Assert.Equal("unavailable", structured.GetProperty("state").GetString());
            Assert.Empty(structured.GetProperty("items").EnumerateArray());
            Assert.False(structured.GetProperty("isTruncated").GetBoolean());
        }
        using (var response = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(4, "pegasus_old_system_folder_search", new { query = "QDOS26070" })))
        {
            var structured = await ReadStructuredContentAsync(response);
            Assert.Equal("unavailable", structured.GetProperty("state").GetString());
            Assert.Empty(structured.GetProperty("items").EnumerateArray());
        }
        using (var blank = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(5, "pegasus_old_system_folder_search", new { query = "   " })))
        {
            using var document = await ReadJsonRpcAsync(blank);
            Assert.True(document.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
            Assert.Contains("1 to 200 characters", document.RootElement.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task MailboxSearchPointsOnlyToAnExactRetainedMailboxMessage()
    {
        var instructionsId = TestMailboxId.From(MailboxId);
        var otherMailboxId = TestMailboxId.From("other-approved-mailbox");
        var source = new FixedMailboxSearchSource(new MailboxSearchResult(
        [
            new(instructionsId, MailboxAddress, "instructions-1", "Same subject", "sender@example.invalid", NowUtc, "preview"),
            new(instructionsId, MailboxAddress, "unretained-same-subject", "Same subject", "sender@example.invalid", NowUtc, "preview"),
            new(instructionsId, MailboxAddress, "never-retained", "Different subject", "sender@example.invalid", NowUtc, "preview"),
            new(otherMailboxId, "other@example.invalid", "instructions-1", "Same subject", "sender@example.invalid", NowUtc, "preview")
        ],
        [
            new(instructionsId, MailboxAddress, OldSystemLookupState.Available),
            new(otherMailboxId, "other@example.invalid", OldSystemLookupState.Available)
        ],
        false));
        using var baseFactory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var factory = WithAutomationMcp(baseFactory).WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IApprovedMailboxSearchSource>();
                services.AddSingleton<IApprovedMailboxSearchSource>(source);
            }));

        var retainedIds = await SeedRetainedAsync(factory, count: 2);
        var otherRetainedId = Guid.NewGuid();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var context = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            await using (context)
            {
                await TestMailboxId.EnsureApprovedAsync(context, "other-approved-mailbox", "other@example.invalid", NowUtc.AddDays(-1));
                await context.SaveChangesAsync();
            }
            await scope.ServiceProvider.GetRequiredService<EfRetainedMailboxMessageStore>().RetainAsync(
                new(
                    otherMailboxId,
                    "other@example.invalid",
                    "instructions-1",
                    "other:instructions-1",
                    NowUtc,
                    1024,
                    new string('B', 64),
                    new(
                        "inbox",
                        "conversation-other",
                        "<other-message@example.invalid>",
                        [],
                        "sender@example.invalid",
                        "Sender",
                        ["intake@example.invalid"],
                        [],
                        [],
                        "Same subject",
                        "Retained body",
                        [],
                        IsRead: false),
                    NowUtc),
                CancellationToken.None);
            await using var read = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            otherRetainedId = await read.RetainedMailboxMessages
                .Where(item => item.MailboxId == otherMailboxId && item.ImmutableMessageId == "instructions-1")
                .Select(item => item.Id)
                .SingleAsync();
        }

        using var client = factory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        using var response = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(1, "pegasus_mail_mailbox_search", new { query = "Same subject" }));
        var items = (await ReadStructuredContentAsync(response)).GetProperty("items").EnumerateArray().ToArray();

        Assert.Equal(retainedIds[0], items[0].GetProperty("retainedMessageId").GetGuid());
        Assert.Equal(JsonValueKind.Null, items[1].GetProperty("retainedMessageId").ValueKind);
        Assert.Equal(JsonValueKind.Null, items[2].GetProperty("retainedMessageId").ValueKind);
        Assert.Equal(otherRetainedId, items[3].GetProperty("retainedMessageId").GetGuid());
        Assert.Equal("instructions-1", items[0].GetProperty("messageId").GetString());
        Assert.Equal(otherMailboxId.ToString("D"), items[3].GetProperty("mailboxId").GetString());
    }

    [Fact]
    public async Task ListAndDetailMirrorTheStaffWorkspaceQueriesBehindTheMailScope()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var ids = await SeedRetainedAsync(mcpFactory, count: 2);
        await SeedClassificationAsync(mcpFactory, $"{MailboxId}-1");
        using var client = mcpFactory.CreateClient();

        // Out-of-scope first: the tool refuses a token without
        // automation.mail, and the denial writes a security event.
        var casesOnlyToken = await RequestTokenAsync(client, "automation.cases");
        using (var denied = await PostMcpAsync(
            client,
            casesOnlyToken,
            ToolCallPayload(1, "pegasus_mail_list", new { })))
        {
            await AssertScopeDeniedAsync(denied, AutomationMcp.MailScope);
        }

        Assert.Equal(1, await CountScopeDenialsAsync(factory));

        var token = await RequestTokenAsync(client, AllScopes);
        using (var response = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(2, "pegasus_mail_list", new { })))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var structured = await ReadStructuredContentAsync(response);
            var items = structured.GetProperty("items").EnumerateArray().ToArray();
            Assert.Equal(2, items.Length);
            Assert.Equal(ids[0], items[0].GetProperty("id").GetGuid());
            Assert.Equal(
                "Message 1 from instructions",
                items[0].GetProperty("subject").GetString());
            Assert.Equal(
                MailboxAddress,
                items[0].GetProperty("mailboxAddress").GetString());
            // Beside caseId and caseReference, a client can tell a Triage
            // Case from an instruction Case.
            Assert.False(items[0].GetProperty("isTriageCase").GetBoolean());
            // The row names who decided its type, so a caller that works only
            // pipeline-decided mail need not read each message to find out.
            Assert.Equal(
                "system-worker:approved-inbox-poller",
                items[0].GetProperty("classificationActor").GetString());
            Assert.True(!items[1].TryGetProperty("classificationActor", out var undecided)
                || undecided.ValueKind == System.Text.Json.JsonValueKind.Null);
            var mailboxes = structured.GetProperty("mailboxes").EnumerateArray().ToArray();
            Assert.Contains(
                mailboxes,
                item => item.GetProperty("mailboxId").GetString() == TestMailboxId.From(MailboxId).ToString("D"));
            Assert.Equal(
                "current",
                structured.GetProperty("freshness").GetProperty("state").GetString());
        }

        Guid firstPageId;
        string continuation;
        using (var firstPage = await PostMcpAsync(client, token,
            ToolCallPayload(20, "pegasus_mail_list", new { pageSize = 1 })))
        {
            var structured = await ReadStructuredContentAsync(firstPage);
            firstPageId = Assert.Single(structured.GetProperty("items").EnumerateArray())
                .GetProperty("id").GetGuid();
            continuation = structured.GetProperty("continuation").GetString()!;
            Assert.False(string.IsNullOrWhiteSpace(continuation));
            // The first page counts the pipeline-decided message with no Case
            // (#1892); the unreceipted one is not the pipeline's decision.
            Assert.Equal(1, structured.GetProperty("awaitingDecisionCount").GetInt32());
        }
        using (var secondPage = await PostMcpAsync(client, token,
            ToolCallPayload(21, "pegasus_mail_list", new { pageSize = 1, continuation })))
        {
            var structured = await ReadStructuredContentAsync(secondPage);
            var secondId = Assert.Single(structured.GetProperty("items").EnumerateArray())
                .GetProperty("id").GetGuid();
            Assert.NotEqual(firstPageId, secondId);
            Assert.True(!structured.TryGetProperty("continuation", out var terminal)
                || terminal.ValueKind == System.Text.Json.JsonValueKind.Null);
            // A continuation page does not repeat the count.
            Assert.True(!structured.TryGetProperty("awaitingDecisionCount", out var count)
                || count.ValueKind == System.Text.Json.JsonValueKind.Null);
        }
        using (var foreignFilter = await PostMcpAsync(client, token,
            ToolCallPayload(22, "pegasus_mail_list", new { folder = "sent", continuation })))
        {
            using var document = await ReadJsonRpcAsync(foreignFilter);
            Assert.True(document.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
            Assert.Contains("The cursor is invalid or no longer applies to this query.",
                document.RootElement.ToString(), StringComparison.Ordinal);
        }

        // A mailbox scope outside the supported range is a content-safe
        // refusal from the same Core validation the staff page relies on.
        using (var response = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(3, "pegasus_mail_list", new { folder = "junk" })))
        {
            using var document = await ReadJsonRpcAsync(response);
            Assert.Contains(
                "inbox, sent, or dismissed",
                document.RootElement.ToString(),
                StringComparison.Ordinal);
        }

        using (var response = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(4, "pegasus_mail_get", new { messageId = ids[0] })))
        {
            var structured = await ReadStructuredContentAsync(response);
            var summary = structured.GetProperty("summary");
            Assert.Equal(ids[0], summary.GetProperty("id").GetGuid());
            Assert.Equal("inbox", structured.GetProperty("folder").GetString());
            Assert.Equal(
                "Please inspect the vehicle at the address supplied.",
                structured.GetProperty("bodyPlainText").GetString());
            Assert.Equal(
                "Please inspect the vehicle at the address supplied.",
                structured.GetProperty("freshBodyPlainText").GetString());
            var attachments = structured.GetProperty("attachments").EnumerateArray().ToArray();
            Assert.Single(attachments);
            Assert.Equal("estimate.pdf", attachments[0].GetProperty("fileName").GetString());
            var classification = structured.GetProperty("classification");
            Assert.Equal(1, classification.GetProperty("version").GetInt32());
            Assert.Equal(
                "Classified",
                classification.GetProperty("current").GetProperty("outcome").GetString());
            Assert.Equal(
                "new-instruction",
                classification.GetProperty("current").GetProperty("category").GetString());
            Assert.Empty(classification.GetProperty("history").EnumerateArray());
            Assert.Contains(
                classification.GetProperty("correctionOptions").EnumerateArray(),
                option => option.GetProperty("value").GetString()
                    == MailClassificationSelection.Combined(MailCategory.NewInstruction, CaseType.Inspection));
        }

        // An unknown message is a content-safe not-found, recorded as failed.
        using (var response = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(5, "pegasus_mail_get", new { messageId = Guid.NewGuid() })))
        {
            using var document = await ReadJsonRpcAsync(response);
            Assert.Contains(
                "not found",
                document.RootElement.ToString(),
                StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal(3, await (await factory.DatabaseAsync).ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM ActionHistory
            WHERE ActorKind = N'Automation'
              AND EventKind = N'pegasus_mail_list'
              AND Outcome = N'Succeeded'
              AND ActorSubjectId = N'pegasus-automation'
            """));
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM ActionHistory
            WHERE ActorKind = N'Automation'
              AND EventKind = N'pegasus_mail_get'
              AND Outcome = N'Succeeded'
            """));
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM ActionHistory
            WHERE ActorKind = N'Automation'
              AND EventKind = N'pegasus_mail_get'
              AND Outcome = N'Failed'
            """));
    }

    private sealed class FixedMailboxSearchSource(MailboxSearchResult result) : IApprovedMailboxSearchSource
    {
        public Task<MailboxSearchResult> SearchAsync(
            Guid? mailboxId,
            string term,
            int maximumItemsPerMailbox,
            CancellationToken cancellationToken) =>
            Task.FromResult(result);
    }

    [Fact]
    public async Task ClassificationCorrectionCarriesTheCaseType()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var ids = await SeedRetainedAsync(mcpFactory, count: 2);
        await SeedClassificationAsync(mcpFactory, $"{MailboxId}-1");
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);

        // The offered options are Correspondence and the four categories.
        using (var read = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(20, "pegasus_mail_get", new { messageId = ids[0] })))
        {
            var structured = await ReadStructuredContentAsync(read);
            var options = structured.GetProperty("classification").GetProperty("correctionOptions")
                .EnumerateArray()
                .Select(option => option.GetProperty("value").GetString())
                .ToArray();
            Assert.Equal(
                MailClassificationSelection.TypeSelectOptions.Select(option => option.Value).ToArray(),
                options);
        }

        // A New instruction correction carries the case type the Worker's
        // allocation reads.
        using (var response = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(
                21,
                "pegasus_mail_correct_classification",
                new
                {
                    messageId = ids[0],
                    expectedClassificationVersion = 1,
                    classificationKey = "new-instruction",
                    workType = "Audit",
                    reason = "The attached instruction is an Audit.",
                    operationKey = "mcp:mail-correct-work-type"
                })))
        {
            var structured = await ReadStructuredContentAsync(response);
            Assert.Equal(2, structured.GetProperty("version").GetInt32());
            Assert.Equal("Audit", structured.GetProperty("current").GetProperty("caseType").GetString());
        }

        using (var combined = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(
                22,
                "pegasus_mail_correct_classification",
                new
                {
                    messageId = ids[0],
                    expectedClassificationVersion = 2,
                    classificationKey = MailClassificationSelection.Combined(
                        MailCategory.NewInstruction, CaseType.Inspection),
                    reason = "The attached instruction is an Inspection.",
                    operationKey = "mcp:mail-correct-combined"
                })))
        {
            var structured = await ReadStructuredContentAsync(combined);
            Assert.Equal(3, structured.GetProperty("version").GetInt32());
            Assert.Equal("Inspection", structured.GetProperty("current").GetProperty("caseType").GetString());
        }

        // A New instruction without its case type is refused and writes nothing.
        using (var noWorkType = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(
                23,
                "pegasus_mail_correct_classification",
                new
                {
                    messageId = ids[0],
                    expectedClassificationVersion = 3,
                    classificationKey = "new-instruction",
                    reason = "Missing case type.",
                    operationKey = "mcp:mail-correct-no-work-type"
                })))
        {
            using var document = await ReadJsonRpcAsync(noWorkType);
            Assert.Contains(
                MailClassificationSelection.UnknownSelectionMessage,
                document.RootElement.ToString(),
                StringComparison.Ordinal);
        }

        using (var final = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(24, "pegasus_mail_get", new { messageId = ids[0] })))
        {
            var structured = await ReadStructuredContentAsync(final);
            Assert.Equal(3, structured.GetProperty("classification").GetProperty("version").GetInt32());
        }
    }

    /// <summary>
    /// Two identical corrections at once: the second looked its key up before the
    /// first was recorded, so it is refused for the version, and the key looked up
    /// again answers it as the repeat it is.
    /// </summary>
    [Fact]
    public async Task ACorrectionThatLosesToItsOwnRepeatAnswersAsAReplay()
    {
        var lookups = new KeyLookupGate();
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory).WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IRetainedMailClassificationStore>();
                services.AddScoped<IRetainedMailClassificationStore>(provider => new MissedLookupClassificationStore(
                    provider.GetRequiredService<EfRetainedMailboxMessageStore>(), lookups));
            }));
        var ids = await SeedRetainedAsync(mcpFactory, count: 2);
        await SeedClassificationAsync(mcpFactory, $"{MailboxId}-1");
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);

        Assert.False((await CorrectAsync(1)).GetProperty("isReplay").GetBoolean());
        lookups.MissNext = true;
        var second = await CorrectAsync(2);

        Assert.False(lookups.MissNext);
        Assert.True(second.GetProperty("isReplay").GetBoolean());
        Assert.Equal(2, second.GetProperty("version").GetInt32());
        Assert.Single(second.GetProperty("history").EnumerateArray());

        async Task<JsonElement> CorrectAsync(int rpcId)
        {
            using var response = await PostMcpAsync(
                client, token, ToolCallPayload(rpcId, "pegasus_mail_correct_classification", new
                {
                    messageId = ids[0],
                    expectedClassificationVersion = 1,
                    classificationKey = "cancellation",
                    reason = "The message is a cancellation.",
                    operationKey = "mcp:mail-correct-twice"
                }));
            return await ReadStructuredContentAsync(response);
        }
    }

    /// <summary>
    /// One key recorded on two messages, as two corrections at the same moment can
    /// leave it, is refused as a key used for another act.
    /// </summary>
    [Fact]
    public async Task AKeyRecordedOnTwoMessagesIsRefused()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var ids = await SeedRetainedAsync(mcpFactory, count: 2);
        await SeedClassificationAsync(mcpFactory, $"{MailboxId}-1");
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        const string operationKey = "mcp:mail-correct-shared";
        var arguments = new
        {
            messageId = ids[0],
            expectedClassificationVersion = 1,
            classificationKey = "cancellation",
            reason = "The message is a cancellation.",
            operationKey
        };
        using (var response = await PostMcpAsync(
            client, token, ToolCallPayload(1, "pegasus_mail_correct_classification", arguments)))
        {
            Assert.False((await ReadStructuredContentAsync(response)).GetProperty("isReplay").GetBoolean());
        }

        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        await using (var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync())
        {
            var entry = await context.ActionHistory.AsNoTracking().SingleAsync(
                item => item.EventKind == "retained_mail_classification_corrected" && item.CorrelationId == operationKey);
            entry.Id = Guid.NewGuid();
            entry.AggregateId = ids[1].ToString("D");
            context.ActionHistory.Add(entry);
            await context.SaveChangesAsync();
        }

        using var refused = await PostMcpAsync(
            client, token, ToolCallPayload(2, "pegasus_mail_correct_classification", arguments));
        Assert.Contains(
            "The operation key was already used for a different act on a message.",
            await ReadErrorTextAsync(refused),
            StringComparison.Ordinal);
    }

    private sealed class KeyLookupGate
    {
        public bool MissNext { get; set; }
    }

    /// <summary>The real store, whose next key lookup answers as it would have before the key was recorded.</summary>
    private sealed class MissedLookupClassificationStore(
        IRetainedMailClassificationStore inner, KeyLookupGate gate) : IRetainedMailClassificationStore
    {
        public Task<MailClassificationDossier?> GetClassificationAsync(Guid messageId, CancellationToken cancellationToken) =>
            inner.GetClassificationAsync(messageId, cancellationToken);

        public Task<MailClassificationCorrectionResult> AppendCorrectionAsync(
            Guid messageId,
            int expectedVersion,
            MailClassificationResult before,
            MailClassificationResult after,
            ActionActor actor,
            string reason,
            DateTimeOffset correctedAtUtc,
            CancellationToken cancellationToken,
            CorrectMailClassificationRequest? keyed = null) =>
            inner.AppendCorrectionAsync(
                messageId, expectedVersion, before, after, actor, reason, correctedAtUtc, cancellationToken, keyed);

        public Task<bool> IsCorrectionRecordedAsync(
            ActionActor actor, CorrectMailClassificationRequest request, CancellationToken cancellationToken)
        {
            if (!gate.MissNext)
            {
                return inner.IsCorrectionRecordedAsync(actor, request, cancellationToken);
            }

            gate.MissNext = false;
            return Task.FromResult(false);
        }
    }

    [Fact]
    public async Task ClassificationCorrectionIsVersionedReplaySafeAndAttributed()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var ids = await SeedRetainedAsync(mcpFactory, count: 2);
        await SeedClassificationAsync(mcpFactory, $"{MailboxId}-1");
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        const string operationKey = "mcp:mail-correct-1";

        // The staff-equivalent correction: same Core command, permanent
        // history, next version.
        using (var response = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(
                11,
                "pegasus_mail_correct_classification",
                new
                {
                    messageId = ids[0],
                    expectedClassificationVersion = 1,
                    classificationKey = "cancellation",
                    reason = "The message is a cancellation, not a new instruction.",
                    operationKey
                })))
        {
            var structured = await ReadStructuredContentAsync(response);
            Assert.Equal(2, structured.GetProperty("version").GetInt32());
            Assert.Equal(
                "automation:pegasus-automation",
                structured.GetProperty("currentActor").GetString());
            Assert.Equal(
                "cancellation",
                structured.GetProperty("current").GetProperty("category").GetString());
            var history = structured.GetProperty("history").EnumerateArray().ToArray();
            Assert.Single(history);
            Assert.Equal(
                "new-instruction",
                history[0].GetProperty("before").GetProperty("category").GetString());
        }

        // The same key repeating the correction answers the classification as it
        // stands, though its version has moved on; with another reason it is refused.
        using (var repeated = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(
                17,
                "pegasus_mail_correct_classification",
                new
                {
                    messageId = ids[0],
                    expectedClassificationVersion = 1,
                    classificationKey = "cancellation",
                    reason = "The message is a cancellation, not a new instruction.",
                    operationKey
                })))
        {
            var structured = await ReadStructuredContentAsync(repeated);
            Assert.True(structured.GetProperty("isReplay").GetBoolean());
            Assert.Equal(2, structured.GetProperty("version").GetInt32());
            Assert.Single(structured.GetProperty("history").EnumerateArray());
        }
        using (var changed = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(
                18,
                "pegasus_mail_correct_classification",
                new
                {
                    messageId = ids[0],
                    expectedClassificationVersion = 1,
                    classificationKey = "cancellation",
                    reason = "Another reason.",
                    operationKey
                })))
        {
            Assert.Contains(
                "The operation key was already used for a different act on a message.",
                await ReadErrorTextAsync(changed),
                StringComparison.Ordinal);
        }

        // A stale expected version is refused with the reload guidance, and
        // nothing further is appended.
        using (var stale = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(
                12,
                "pegasus_mail_correct_classification",
                new
                {
                    messageId = ids[0],
                    expectedClassificationVersion = 1,
                    classificationKey = "cancellation",
                    reason = "Retry with a stale version.",
                    operationKey = "mcp:mail-correct-stale"
                })))
        {
            using var document = await ReadJsonRpcAsync(stale);
            Assert.Contains(
                "classification changed",
                document.RootElement.ToString(),
                StringComparison.OrdinalIgnoreCase);
        }

        // A key outside the correction options is refused before the command.
        using (var invalid = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(
                13,
                "pegasus_mail_correct_classification",
                new
                {
                    messageId = ids[0],
                    expectedClassificationVersion = 2,
                    classificationKey = "query",
                    reason = "A removed code is refused.",
                    operationKey = "mcp:mail-correct-invalid"
                })))
        {
            using var document = await ReadJsonRpcAsync(invalid);
            Assert.Contains(
                MailClassificationSelection.UnknownSelectionMessage,
                document.RootElement.ToString(),
                StringComparison.Ordinal);
        }

        // A message with no classification decision cannot be corrected.
        using (var unclassified = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(
                14,
                "pegasus_mail_correct_classification",
                new
                {
                    messageId = ids[1],
                    expectedClassificationVersion = 1,
                    classificationKey = "cancellation",
                    reason = "No decision exists for this message.",
                    operationKey = "mcp:mail-correct-unclassified"
                })))
        {
            using var document = await ReadJsonRpcAsync(unclassified);
            Assert.Contains(
                "no classification decision",
                document.RootElement.ToString(),
                StringComparison.Ordinal);
        }

        // Mutations demand the mcp:-prefixed caller idempotency key.
        using (var missingKey = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(
                15,
                "pegasus_mail_correct_classification",
                new
                {
                    messageId = ids[0],
                    expectedClassificationVersion = 2,
                    classificationKey = "cancellation",
                    reason = "No operation key.",
                    operationKey = "not-prefixed"
                })))
        {
            using var document = await ReadJsonRpcAsync(missingKey);
            Assert.Contains(
                "operation key",
                document.RootElement.ToString(),
                StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal(2, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"""
            SELECT COUNT(*) FROM ActionHistory
            WHERE ActorKind = N'Automation'
              AND EventKind = N'pegasus_mail_correct_classification'
              AND Outcome = N'Succeeded'
              AND CorrelationId = N'{operationKey}'
              AND ActorSubjectId = N'pegasus-automation'
            """));
        Assert.Equal(4, await (await factory.DatabaseAsync).ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM ActionHistory
            WHERE ActorKind = N'Automation'
              AND EventKind = N'pegasus_mail_correct_classification'
              AND Outcome = N'Failed'
            """));

        // The corrected dossier is what the workspace now reads: version 2,
        // one permanent history entry, prior decision preserved.
        using (var response = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(16, "pegasus_mail_get", new { messageId = ids[0] })))
        {
            var structured = await ReadStructuredContentAsync(response);
            var classification = structured.GetProperty("classification");
            Assert.Equal(2, classification.GetProperty("version").GetInt32());
            Assert.Equal(
                "cancellation",
                classification.GetProperty("current").GetProperty("category").GetString());
            Assert.Single(classification.GetProperty("history").EnumerateArray());
        }
    }

    /// <summary>
    /// Link to Case is the staff act on a message: the Automation
    /// Actor reads the destinations the dialog offers and links through the
    /// same Core command, under a lease held for that one command.
    /// </summary>
    [Fact]
    public async Task TheActorLinksAMessageToACaseThroughTheStaffCommand()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var ids = await SeedRetainedAsync(mcpFactory, count: 2);
        await SeedClassificationAsync(mcpFactory, $"{MailboxId}-1");
        await SeedClassificationAsync(mcpFactory, $"{MailboxId}-0", sourceHash: 'F');
        var receiptId = await ReceiptIdAsync(mcpFactory, $"{MailboxId}-1");
        var caseId = await ImageIntakeTestData.SeedCaseAsync(
            mcpFactory.Services,
            await ReceiptIdAsync(mcpFactory, $"{MailboxId}-0"),
            "MAIL41001",
            nameof(Pegasus.Core.Workflow.CaseLifecycleState.Review));
        using var client = mcpFactory.CreateClient();

        var casesOnlyToken = await RequestTokenAsync(client, "automation.cases");
        using (var denied = await PostMcpAsync(
            client,
            casesOnlyToken,
            ToolCallPayload(30, "pegasus_mail_link_destinations", new { messageId = ids[0] })))
        {
            await AssertScopeDeniedAsync(denied, AutomationMcp.MailScope);
        }

        var token = await RequestTokenAsync(client, AllScopes);
        long intakeVersion;
        using (var response = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(31, "pegasus_mail_get", new { messageId = ids[0] })))
        {
            var structured = await ReadStructuredContentAsync(response);
            intakeVersion = structured.GetProperty("intakeVersion").GetInt64();
            Assert.True(structured.GetProperty("canLinkCase").GetBoolean());
        }

        long caseVersion;
        using (var response = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(32, "pegasus_mail_link_destinations", new { messageId = ids[0], query = "MAIL41001" })))
        {
            var structured = await ReadStructuredContentAsync(response);
            Assert.Equal(intakeVersion, structured.GetProperty("intakeVersion").GetInt64());
            var destination = Assert.Single(structured.GetProperty("items").EnumerateArray());
            Assert.Equal(caseId, destination.GetProperty("caseId").GetGuid());
            Assert.False(destination.GetProperty("isTriageCase").GetBoolean());
            caseVersion = destination.GetProperty("version").GetInt64();
        }

        // A stale intake version is refused with the reload guidance, and
        // nothing is linked.
        using (var stale = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(33, "pegasus_mail_link_case", new
            {
                messageId = ids[0],
                caseId,
                expectedIntakeVersion = intakeVersion + 1,
                expectedCaseVersion = caseVersion,
                reason = "The message names this Case.",
                operationKey = "mcp:mail-link-stale"
            })))
        {
            using var document = await ReadJsonRpcAsync(stale);
            Assert.True(document.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
            Assert.Contains("reload it with pegasus_mail_get", document.RootElement.ToString(), StringComparison.Ordinal);
        }
        await AssertLinkedAsync(mcpFactory, receiptId, expectedCaseId: null, expectedHistoryCount: 0);

        using (var response = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(34, "pegasus_mail_link_case", new
            {
                messageId = ids[0],
                caseId,
                expectedIntakeVersion = intakeVersion,
                expectedCaseVersion = caseVersion,
                reason = "The message names this Case.",
                operationKey = "mcp:mail-link-1"
            })))
        {
            var structured = await ReadStructuredContentAsync(response);
            Assert.Equal(caseId, structured.GetProperty("summary").GetProperty("caseId").GetGuid());
            Assert.False(structured.GetProperty("canLinkCase").GetBoolean());
        }
        await AssertLinkedAsync(mcpFactory, receiptId, caseId, expectedHistoryCount: 1);

        // A linked message is no longer a destination's source; a second link
        // is refused and changes nothing.
        using (var again = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(35, "pegasus_mail_link_case", new
            {
                messageId = ids[0],
                caseId,
                expectedIntakeVersion = intakeVersion + 1,
                expectedCaseVersion = caseVersion,
                reason = "Linking again.",
                operationKey = "mcp:mail-link-2"
            })))
        {
            using var document = await ReadJsonRpcAsync(again);
            Assert.True(document.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
        }
        await AssertLinkedAsync(mcpFactory, receiptId, caseId, expectedHistoryCount: 1);

        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM ActionHistory
            WHERE ActorKind = N'Automation'
              AND EventKind = N'pegasus_mail_link_case'
              AND Outcome = N'Succeeded'
              AND CorrelationId = N'mcp:mail-link-1'
            """));
        Assert.Equal(2, await (await factory.DatabaseAsync).ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM ActionHistory
            WHERE ActorKind = N'Automation'
              AND EventKind = N'pegasus_mail_link_case'
              AND Outcome = N'Failed'
            """));
    }

    /// <summary>
    /// Unlink and Change linked Case are the message page's other two link
    /// acts: the Actor changes a linked message to another Case, the
    /// new Case read from the destinations a linked message is offered, then
    /// unlinks it, each under the linked Case's version from the message. An
    /// unlink naming a Case the message is not linked to is refused as stale.
    /// </summary>
    [Fact]
    public async Task TheActorChangesAndUnlinksAMessagesCaseThroughTheStaffCommands()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var ids = await SeedRetainedAsync(mcpFactory, count: 3);
        var messageId = ids[1];
        await SeedClassificationAsync(mcpFactory, $"{MailboxId}-1");
        await SeedClassificationAsync(mcpFactory, $"{MailboxId}-0", sourceHash: 'F');
        await SeedClassificationAsync(mcpFactory, $"{MailboxId}-2", sourceHash: 'C');
        var receiptId = await ReceiptIdAsync(mcpFactory, $"{MailboxId}-1");
        var firstCaseId = await ImageIntakeTestData.SeedCaseAsync(
            mcpFactory.Services,
            await ReceiptIdAsync(mcpFactory, $"{MailboxId}-0"),
            "MAIL42001",
            nameof(Pegasus.Core.Workflow.CaseLifecycleState.Review));
        var secondCaseId = await ImageIntakeTestData.SeedCaseAsync(
            mcpFactory.Services,
            await ReceiptIdAsync(mcpFactory, $"{MailboxId}-2"),
            "MAIL42002",
            nameof(Pegasus.Core.Workflow.CaseLifecycleState.Review));
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);

        long intakeVersion;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(40, "pegasus_mail_get", new { messageId })))
        {
            intakeVersion = (await ReadStructuredContentAsync(response)).GetProperty("intakeVersion").GetInt64();
        }

        long caseVersion;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(
            41, "pegasus_mail_link_destinations", new { messageId, query = "MAIL42001" })))
        {
            var destination = Assert.Single((await ReadStructuredContentAsync(response)).GetProperty("items").EnumerateArray());
            Assert.Equal(firstCaseId, destination.GetProperty("caseId").GetGuid());
            caseVersion = destination.GetProperty("version").GetInt64();
        }

        long linkedCaseVersion;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(42, "pegasus_mail_link_case", new
        {
            messageId,
            caseId = firstCaseId,
            expectedIntakeVersion = intakeVersion,
            expectedCaseVersion = caseVersion,
            reason = "The message names this Case.",
            operationKey = "mcp:mail-change-link"
        })))
        {
            var structured = await ReadStructuredContentAsync(response);
            Assert.True(structured.GetProperty("canChangeLinkedCase").GetBoolean());
            intakeVersion = structured.GetProperty("intakeVersion").GetInt64();
            linkedCaseVersion = structured.GetProperty("linkedCaseVersion").GetInt64();
        }
        Assert.Equal(firstCaseId, await ActiveCaseIdAsync(mcpFactory, receiptId));

        // A linked message is offered the Cases its link may change to.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(
            43, "pegasus_mail_link_destinations", new { messageId, query = "MAIL42002" })))
        {
            var destination = Assert.Single((await ReadStructuredContentAsync(response)).GetProperty("items").EnumerateArray());
            Assert.Equal(secondCaseId, destination.GetProperty("caseId").GetGuid());
            caseVersion = destination.GetProperty("version").GetInt64();
        }

        // Unlink names the Case the message is linked to; any other is stale.
        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(44, "pegasus_mail_link_case", new
        {
            messageId,
            caseId = secondCaseId,
            action = "unlink",
            expectedIntakeVersion = intakeVersion,
            expectedCaseVersion = caseVersion,
            reason = "Not this Case.",
            operationKey = "mcp:mail-unlink-wrong"
        })))
        {
            Assert.Contains("reload it with pegasus_mail_get", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }
        Assert.Equal(firstCaseId, await ActiveCaseIdAsync(mcpFactory, receiptId));

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(45, "pegasus_mail_link_case", new
        {
            messageId,
            caseId = secondCaseId,
            action = "change",
            expectedIntakeVersion = intakeVersion,
            expectedCaseVersion = caseVersion,
            linkedCaseVersion,
            reason = "The message belongs with the other Case.",
            operationKey = "mcp:mail-change"
        })))
        {
            var structured = await ReadStructuredContentAsync(response);
            intakeVersion = structured.GetProperty("intakeVersion").GetInt64();
            linkedCaseVersion = structured.GetProperty("linkedCaseVersion").GetInt64();
        }
        Assert.Equal(secondCaseId, await ActiveCaseIdAsync(mcpFactory, receiptId));

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(46, "pegasus_mail_link_case", new
        {
            messageId,
            caseId = secondCaseId,
            action = "unlink",
            expectedIntakeVersion = intakeVersion,
            expectedCaseVersion = linkedCaseVersion,
            reason = "The message belongs with no Case.",
            operationKey = "mcp:mail-unlink"
        })))
        {
            var structured = await ReadStructuredContentAsync(response);
            Assert.False(structured.GetProperty("canChangeLinkedCase").GetBoolean());
        }
        Assert.Null(await ActiveCaseIdAsync(mcpFactory, receiptId));
    }

    /// <summary>
    /// A link, a change of linked Case and an unlink repeated under their own
    /// keys answer the message as it stands, although each moved the versions it
    /// was sent with; the same key with other details is refused, and nothing is
    /// recorded twice.
    /// </summary>
    [Fact]
    public async Task ARepeatedLinkChangeOrUnlinkAnswersTheMessageAsItStands()
    {
        const string usedSentence = "The operation key was already used with different details.";
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var (messageId, receiptId, firstCaseId, secondCaseId) = await SeedTwoCasesAsync(mcpFactory, "MAIL43001", "MAIL43002");
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var rpcId = 50;

        long intakeVersion;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(rpcId++, "pegasus_mail_get", new { messageId })))
        {
            intakeVersion = (await ReadStructuredContentAsync(response)).GetProperty("intakeVersion").GetInt64();
        }

        object Link(string reason) => new
        {
            messageId,
            caseId = firstCaseId,
            expectedIntakeVersion = intakeVersion,
            expectedCaseVersion = 0,
            reason,
            operationKey = "mcp:mail-repeat-link"
        };
        var link = Link("The message names this Case.");
        var otherLink = Link("Another reason.");
        var linked = await ActAsync(link);
        Assert.False(linked.GetProperty("isReplay").GetBoolean());
        var linkedAgain = await ActAsync(link);
        Assert.True(linkedAgain.GetProperty("isReplay").GetBoolean());
        Assert.Equal(firstCaseId, linkedAgain.GetProperty("summary").GetProperty("caseId").GetGuid());
        Assert.Contains(usedSentence, await RefusedAsync(otherLink), StringComparison.Ordinal);
        await AssertLinkedAsync(mcpFactory, receiptId, firstCaseId, expectedHistoryCount: 1);

        object Change(string reason) => new
        {
            messageId,
            caseId = secondCaseId,
            action = "change",
            expectedIntakeVersion = linked.GetProperty("intakeVersion").GetInt64(),
            expectedCaseVersion = 0,
            linkedCaseVersion = linked.GetProperty("linkedCaseVersion").GetInt64(),
            reason,
            operationKey = "mcp:mail-repeat-change"
        };
        var change = Change("The message belongs with the other Case.");
        var changed = await ActAsync(change);
        Assert.False(changed.GetProperty("isReplay").GetBoolean());
        var changedAgain = await ActAsync(change);
        Assert.True(changedAgain.GetProperty("isReplay").GetBoolean());
        Assert.Equal(
            changed.GetProperty("intakeVersion").GetInt64(),
            changedAgain.GetProperty("intakeVersion").GetInt64());
        Assert.Contains(usedSentence, await RefusedAsync(Change("Another reason.")), StringComparison.Ordinal);

        // The link's own repeat answers the message as it is now, on the other Case.
        var linkedLater = await ActAsync(link);
        Assert.True(linkedLater.GetProperty("isReplay").GetBoolean());
        Assert.Equal(secondCaseId, linkedLater.GetProperty("summary").GetProperty("caseId").GetGuid());
        await AssertLinkedAsync(mcpFactory, receiptId, secondCaseId, expectedHistoryCount: 3);

        object Unlink(string operationKey) => new
        {
            messageId,
            caseId = secondCaseId,
            action = "unlink",
            expectedIntakeVersion = changed.GetProperty("intakeVersion").GetInt64(),
            expectedCaseVersion = changed.GetProperty("linkedCaseVersion").GetInt64(),
            reason = "The message belongs with no Case.",
            operationKey
        };
        Assert.Contains(usedSentence, await RefusedAsync(Unlink("mcp:mail-repeat-change")), StringComparison.Ordinal);
        var unlink = Unlink("mcp:mail-repeat-unlink");
        Assert.False((await ActAsync(unlink)).GetProperty("isReplay").GetBoolean());
        Assert.True((await ActAsync(unlink)).GetProperty("isReplay").GetBoolean());
        await AssertLinkedAsync(mcpFactory, receiptId, expectedCaseId: null, expectedHistoryCount: 4);

        async Task<JsonElement> ActAsync(object arguments)
        {
            using var response = await PostMcpAsync(
                client, token, ToolCallPayload(rpcId++, "pegasus_mail_link_case", arguments));
            return await ReadStructuredContentAsync(response);
        }

        async Task<string> RefusedAsync(object arguments)
        {
            using var response = await PostMcpAsync(
                client, token, ToolCallPayload(rpcId++, "pegasus_mail_link_case", arguments));
            return await ReadErrorTextAsync(response);
        }
    }

    /// <summary>
    /// A change of linked Case is one write: when the link to the new Case is
    /// refused after the unlink was made, the unlink is not kept either, and the
    /// message stays with the Case it had.
    /// </summary>
    [Fact]
    public async Task AChangeWhoseLinkIsRefusedLeavesTheMessageOnItsCase()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var (_, receiptId, firstCaseId, secondCaseId) = await SeedTwoCasesAsync(mcpFactory, "MAIL44001", "MAIL44002");
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
        await using var scope = mcpFactory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var links = services.GetRequiredService<ILinkIntake>();
        var leases = services.GetRequiredService<CaseEditLeases>();
        var intakeVersion = await IntakeVersionAsync();
        var lease = await leases.ClaimAsync(
            new(firstCaseId, 0, staff, Guid.NewGuid().ToString("N")), CancellationToken.None);
        await links.ExecuteAsync(new LinkIntakeRequest(
            receiptId, firstCaseId, intakeVersion, lease.Version, lease.Token, staff, "mail-atomic-link", "The message names this Case."));
        var linkedVersion = await IntakeVersionAsync();
        var linkedCaseVersion = await GetWorkflowVersionAsync(mcpFactory, firstCaseId);

        // The link ended the lease it was made under. The linked Case is held
        // again and the new Case is not, so the unlink is made and the link
        // after it is refused.
        var linkedLease = await leases.ClaimAsync(
            new(firstCaseId, linkedCaseVersion, staff, Guid.NewGuid().ToString("N")), CancellationToken.None);
        var refused = await Assert.ThrowsAsync<CaseEditLeaseExpiredException>(() => links.ChangeAsync(new ChangeIntakeLinkRequest(
            receiptId,
            secondCaseId,
            linkedVersion,
            0,
            new string('0', 32),
            linkedLease.Version,
            linkedLease.Token,
            staff,
            "mail-atomic-change",
            "The message belongs with the other Case.")));
        Assert.Equal(secondCaseId, refused.CaseId);

        await AssertLinkedAsync(mcpFactory, receiptId, firstCaseId, expectedHistoryCount: 1);
        Assert.Equal(linkedVersion, await IntakeVersionAsync());

        async Task<long> IntakeVersionAsync()
        {
            await using var db = await services.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            return await db.IntakeReceipts.Where(item => item.Id == receiptId).Select(item => item.Version).SingleAsync();
        }
    }

    /// <summary>
    /// Dismiss and Restore are the staff acts on a message: the
    /// Automation Actor takes a message out of the incoming scopes and brings
    /// it back, in its own name.
    /// </summary>
    [Fact]
    public async Task TheActorDismissesAndRestoresAMessageInItsOwnName()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var ids = await SeedRetainedAsync(mcpFactory, count: 1);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, "automation.mail");

        using (var refused = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(2, "pegasus_mail_action", new
            {
                messageId = ids[0],
                action = "archive",
                operationKey = "mcp:mail-unknown-action"
            })))
        {
            Assert.Contains("dismiss, restore", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        using (var response = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(3, "pegasus_mail_action", new
            {
                messageId = ids[0],
                action = "dismiss",
                operationKey = "mcp:mail-dismiss"
            })))
        {
            var dismissed = await ReadStructuredContentAsync(response);
            Assert.True(dismissed.GetProperty("isDismissed").GetBoolean());
        }

        using (var response = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(4, "pegasus_mail_action", new
            {
                messageId = ids[0],
                action = "restore",
                operationKey = "mcp:mail-restore"
            })))
        {
            var restored = await ReadStructuredContentAsync(response);
            Assert.False(restored.GetProperty("isDismissed").GetBoolean());
        }

        Assert.Equal(2, await (await factory.DatabaseAsync).ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM ActionHistory
            WHERE ActorKind = N'Automation'
              AND AggregateType = N'automation_mcp'
              AND EventKind = N'pegasus_mail_action'
              AND Outcome = N'Succeeded'
            """));
    }

    /// <summary>
    /// The classifier agent's attachment read: the text the intake reader put
    /// in the message's search documents, by the attachment's position, cut at
    /// the caller's cap; a position the message does not have is refused.
    /// </summary>
    [Fact]
    public async Task AnAttachmentsExtractedTextIsAMailScopeReadBoundedByTheCaller()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var ids = await SeedRetainedAsync(mcpFactory, count: 1);
        await SeedClassificationAsync(
            mcpFactory,
            $"{MailboxId}-0",
            searchDocuments:
            [
                new("message body", null, "Please inspect the vehicle at the address supplied."),
                new("message, attachment 1", "estimate.pdf", "URGENT VEHICLE INSPECTION REQUIRED. Our Ref SJG/S515485.001. Client reg VO09JNR.", 0)
            ]);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);

        using (var response = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(1, "pegasus_mail_attachment_text", new { messageId = ids[0], attachmentOrdinal = 0 })))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var structured = await ReadStructuredContentAsync(response);
            Assert.Equal("estimate.pdf", structured.GetProperty("fileName").GetString());
            Assert.Equal("application/pdf", structured.GetProperty("mediaType").GetString());
            Assert.StartsWith(
                "URGENT VEHICLE INSPECTION REQUIRED",
                structured.GetProperty("text").GetString(),
                StringComparison.Ordinal);
            Assert.False(structured.GetProperty("isTruncated").GetBoolean());
        }

        using (var response = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(2, "pegasus_mail_attachment_text", new { messageId = ids[0], attachmentOrdinal = 0, maximumCharacters = 6 })))
        {
            var structured = await ReadStructuredContentAsync(response);
            Assert.Equal("URGENT", structured.GetProperty("text").GetString());
            Assert.True(structured.GetProperty("isTruncated").GetBoolean());
        }

        using (var refused = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(3, "pegasus_mail_attachment_text", new { messageId = ids[0], attachmentOrdinal = 3 })))
        {
            using var document = await ReadJsonRpcAsync(refused);
            Assert.True(document.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
            Assert.Contains("1 attachment(s)", document.RootElement.ToString(), StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// The plate reads the Worker recorded for a message's photographs, read
    /// back without any recognition: the one registration they
    /// agree on is read, a message with no reads is none.
    /// </summary>
    [Fact]
    public async Task ThePhotoRegistrationsAreTheRecordedReadsBehindTheMailScope()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var ids = await SeedRetainedAsync(mcpFactory, count: 2);
        await SeedClassificationAsync(mcpFactory, $"{MailboxId}-0");
        await SeedClassificationAsync(mcpFactory, $"{MailboxId}-1", sourceHash: 'F');
        var receiptId = await ReceiptIdAsync(mcpFactory, $"{MailboxId}-0");
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            var suggestions = scope.ServiceProvider.GetRequiredService<IVrmSuggestionStore>();
            foreach (var (fileName, hash) in new[] { ("front.jpg", 'A'), ("rear.jpg", 'B') })
            {
                var assetId = Guid.NewGuid();
                var storageKey = $"test:{assetId:N}";
                await using (var context = await contextFactory.CreateDbContextAsync())
                {
                    context.IntakeAssets.Add(new()
                    {
                        Id = assetId,
                        IntakeReceiptId = receiptId,
                        SourceLabel = $"message, {fileName}",
                        FileName = fileName,
                        MediaType = "image/jpeg",
                        Kind = "attachment",
                        Disposition = "attachment",
                        ContentLength = 2048,
                        ContentHash = new string(hash, 64),
                        StorageKey = storageKey
                    });
                    await context.SaveChangesAsync();
                }
                await suggestions.RecordAsync(
                    new(
                        receiptId,
                        assetId,
                        storageKey,
                        new string(hash, 64),
                        "fast-alpr-onnx",
                        "1",
                        string.Empty,
                        VrmRecognitionOutcomeKind.Suggested,
                        "SH65HTL",
                        0.95,
                        null,
                        null,
                        $"vrm-scan:{receiptId:N}:{assetId:N}"),
                    CancellationToken.None);
            }
        }
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);

        // SeedRetainedAsync lists newest first: ids[1] is message 0.
        using (var response = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(1, "pegasus_mail_photo_registrations", new { messageId = ids[1] })))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var structured = await ReadStructuredContentAsync(response);
            Assert.Equal(ids[1], structured.GetProperty("messageId").GetGuid());
            Assert.Equal("read", structured.GetProperty("state").GetString());
            Assert.Equal("SH65HTL", structured.GetProperty("registration").GetString());
            Assert.Equal(
                "SH65HTL",
                Assert.Single(structured.GetProperty("readRegistrations").EnumerateArray()).GetString());
        }

        using (var response = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(2, "pegasus_mail_photo_registrations", new { messageId = ids[0] })))
        {
            var structured = await ReadStructuredContentAsync(response);
            Assert.Equal("none", structured.GetProperty("state").GetString());
            Assert.True(!structured.TryGetProperty("registration", out var registration)
                || registration.ValueKind == System.Text.Json.JsonValueKind.Null);
            Assert.Empty(structured.GetProperty("readRegistrations").EnumerateArray());
        }

        using (var refused = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(3, "pegasus_mail_photo_registrations", new { messageId = Guid.NewGuid() })))
        {
            using var document = await ReadJsonRpcAsync(refused);
            Assert.True(document.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
            Assert.Contains("not found", document.RootElement.ToString(), StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// The Automation Actor marks a message Response Needed with its reason and
    /// removes the tag, and the read carries it. A removed tag is not set again.
    /// </summary>
    [Fact]
    public async Task ResponseNeededIsMarkedAndRemovedThroughMailAction()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var ids = await SeedRetainedAsync(mcpFactory, count: 1);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, "automation.mail");

        using (var response = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(2, "pegasus_mail_action", new
            {
                messageId = ids[0],
                action = "response_needed",
                reason = "The sender asks when the report will be ready.",
                operationKey = "mcp:mail-mark"
            })))
        {
            var marked = await ReadStructuredContentAsync(response);
            Assert.True(marked.GetProperty("isResponseNeededMarked").GetBoolean());
            Assert.False(marked.GetProperty("isResponseNeededRemoved").GetBoolean());
        }

        using (var response = await PostMcpAsync(
            client, token, ToolCallPayload(3, "pegasus_mail_get", new { messageId = ids[0] })))
        {
            var detail = await ReadStructuredContentAsync(response);
            Assert.Equal("response_needed", detail.GetProperty("summary").GetProperty("responseTag").GetString());
        }

        using (var response = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(4, "pegasus_mail_action", new
            {
                messageId = ids[0],
                action = "remove_response_needed",
                operationKey = "mcp:mail-unmark"
            })))
        {
            var removed = await ReadStructuredContentAsync(response);
            Assert.True(removed.GetProperty("isResponseNeededRemoved").GetBoolean());
        }

        using (var response = await PostMcpAsync(
            client, token, ToolCallPayload(5, "pegasus_mail_get", new { messageId = ids[0] })))
        {
            var detail = await ReadStructuredContentAsync(response);
            var summary = detail.GetProperty("summary");
            Assert.True(!summary.TryGetProperty("responseTag", out var tag) || tag.ValueKind == JsonValueKind.Null);
        }
    }

    /// <summary>
    /// The list narrows to what Pegasus kept in a window, each message says
    /// when it was kept, a continuation belongs to its window, and an inverted
    /// window is refused.
    /// </summary>
    [Fact]
    public async Task TheListNarrowsToWhatPegasusKeptInAWindow()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var ids = await SeedRetainedAsync(mcpFactory, count: 3);
        var late = NowUtc.AddDays(1);
        // The two received first were kept a day late.
        await (await factory.DatabaseAsync).ExecuteAsync(
            $"UPDATE RetainedMailboxMessages SET RetainedAtUtc = '{late:O}' WHERE Id IN ('{ids[1]:D}', '{ids[2]:D}')");
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.MailScope);

        string continuation;
        using (var first = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_mail_list", new
        {
            retainedAfterUtc = NowUtc, retainedUntilUtc = late, pageSize = 1
        })))
        {
            var structured = await ReadStructuredContentAsync(first);
            var item = Assert.Single(structured.GetProperty("items").EnumerateArray());
            Assert.Equal(ids[1], item.GetProperty("id").GetGuid());
            Assert.Equal(late, item.GetProperty("retainedAtUtc").GetDateTimeOffset());
            continuation = structured.GetProperty("continuation").GetString()!;
        }

        using (var second = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_mail_list", new
        {
            retainedAfterUtc = NowUtc, retainedUntilUtc = late, pageSize = 1, continuation
        })))
        {
            var structured = await ReadStructuredContentAsync(second);
            Assert.Equal(
                ids[2], Assert.Single(structured.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
            Assert.Equal(JsonValueKind.Null, structured.GetProperty("continuation").ValueKind);
        }

        using (var otherWindow = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_mail_list", new
        {
            retainedAfterUtc = NowUtc, continuation
        })))
        {
            Assert.Contains(
                "The cursor is invalid or no longer applies to this query.",
                await ReadErrorTextAsync(otherWindow),
                StringComparison.Ordinal);
        }

        foreach (var until in new[] { NowUtc, NowUtc.AddMinutes(-1) })
        {
            using var inverted = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_mail_list", new
            {
                retainedAfterUtc = NowUtc, retainedUntilUtc = until
            }));
            Assert.Contains(
                "retainedAfterUtc must be earlier than retainedUntilUtc.",
                await ReadErrorTextAsync(inverted),
                StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Seeds retained inbox messages exactly as the poller's retention path
    /// writes them, plus the poll state the freshness read model consumes —
    /// the same fixture shape as <see cref="MailWorkspaceWebTests"/>.
    /// </summary>
    private static async Task<Guid[]> SeedRetainedAsync(
        Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory,
        int count)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using (var context = await contextFactory.CreateDbContextAsync())
        {
            var approvedMailboxId = await TestMailboxId.EnsureApprovedAsync(
                context, MailboxId, MailboxAddress, NowUtc.AddDays(-1));
            if (!await context.ApprovedInboxPollStates.AnyAsync(item => item.ApprovedMailboxId == approvedMailboxId))
            {
                context.ApprovedInboxPollStates.Add(new()
                {
                    ApprovedMailboxId = approvedMailboxId,
                    MailboxAddress = MailboxAddress,
                    ScopeFingerprint = new string('A', 64),
                    ActivatedAtUtc = NowUtc.AddDays(-1),
                    DueAtUtc = NowUtc,
                    LastCompletedAtUtc = NowUtc.AddMinutes(-1)
                });
                await context.SaveChangesAsync();
            }
        }

        var store = scope.ServiceProvider.GetRequiredService<EfRetainedMailboxMessageStore>();
        for (var index = 0; index < count; index++)
        {
            var identity = $"{MailboxId}-{index}";
            await store.RetainAsync(
                new(
                    TestMailboxId.From(MailboxId),
                    MailboxAddress,
                    identity,
                    $"{MailboxId.Length}:{MailboxId}{identity}",
                    NowUtc.AddMinutes(-count + index),
                    1024,
                    new string('A', 64),
                    new(
                        "inbox",
                        $"conversation-{MailboxId}",
                        $"<{identity}@example.invalid>",
                        [],
                        "sender@example.invalid",
                        "A Sender",
                        ["intake@collisionengineers.co.uk"],
                        [],
                        [],
                        $"Message {index} from {MailboxId}",
                        "Please inspect the vehicle at the address supplied.",
                        [new("estimate.pdf", "application/pdf", 2048)],
                        IsRead: false),
                    NowUtc),
                CancellationToken.None);
        }

        await using var readContext = await contextFactory.CreateDbContextAsync();
        return await readContext.RetainedMailboxMessages
            .AsNoTracking()
            .Where(item => item.MailboxId == TestMailboxId.From(MailboxId))
            .OrderByDescending(item => item.ReceivedAtUtc)
            .Select(item => item.Id)
            .ToArrayAsync();
    }

    /// <summary>
    /// Stores the classified-instruction intake receipt the classification
    /// read model joins on for the seeded message identity.
    /// </summary>
    private static async Task SeedClassificationAsync(
        Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory,
        string messageId,
        char sourceHash = 'E',
        IReadOnlyList<IntakeSearchDocument>? searchDocuments = null)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IIntakeReceiptStore>().StoreAsync(
            new(
                SourceFileName: "classified-instruction.eml",
                MediaType: "message/rfc822",
                SourceLength: 1,
                SourceHash: new string(sourceHash, 64),
                SourceIdentity: new(
                    IntakeSourceChannel.Mailbox,
                    MailboxId.Length + ":" + MailboxId + messageId),
                ReceivedAtUtc: NowUtc,
                ProcessedAtUtc: NowUtc,
                Actor: "system-worker:approved-inbox-poller",
                Decision: IntakeDecision.NeedsSorting,
                DecisionReason: "Fixture evaluation.",
                Evidence: [],
                Fields: [],
                InstructionDraft: null,
                MissingFields: [],
                FailureCode: null,
                FailureReason: null,
                SourceReaderKey: "protocol_reader",
                SourceReaderVersion: "1",
                ExtractionPolicyKey: "protocol_policy",
                ExtractionPolicyVersion: 1,
                Assets: [],
                MailClassificationDecision: MailClassificationResult.Classified(
                    MailCategory.NewInstruction,
                    [new("attachment.engineer-notification", true, "An attached document contains the generated title.")],
                    "An accepted Inspection instruction was recognised.",
                    "qdos_mail_classification",
                    3),
                SearchDocuments: searchDocuments),
            CancellationToken.None);
    }

    private static async Task<Guid> ReceiptIdAsync(
        Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory,
        string messageId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var externalToken = $"{MailboxId.Length}:{MailboxId}{messageId}";
        return await context.IntakeReceipts
            .Where(item => item.SourceChannel == "mailbox" && item.ExternalReceiptToken == externalToken)
            .Select(item => item.Id)
            .SingleAsync();
    }

    /// <summary>One retained message with its received file, and two Cases it can be linked to.</summary>
    private static async Task<(Guid MessageId, Guid ReceiptId, Guid FirstCaseId, Guid SecondCaseId)> SeedTwoCasesAsync(
        Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory,
        string firstReference,
        string secondReference)
    {
        var ids = await SeedRetainedAsync(factory, count: 3);
        await SeedClassificationAsync(factory, $"{MailboxId}-1");
        await SeedClassificationAsync(factory, $"{MailboxId}-0", sourceHash: 'F');
        await SeedClassificationAsync(factory, $"{MailboxId}-2", sourceHash: 'C');
        var firstCaseId = await ImageIntakeTestData.SeedCaseAsync(
            factory.Services,
            await ReceiptIdAsync(factory, $"{MailboxId}-0"),
            firstReference,
            nameof(CaseLifecycleState.Review));
        var secondCaseId = await ImageIntakeTestData.SeedCaseAsync(
            factory.Services,
            await ReceiptIdAsync(factory, $"{MailboxId}-2"),
            secondReference,
            nameof(CaseLifecycleState.Review));
        return (ids[1], await ReceiptIdAsync(factory, $"{MailboxId}-1"), firstCaseId, secondCaseId);
    }

    private static async Task<Guid?> ActiveCaseIdAsync(
        Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory,
        Guid receiptId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        return (await context.IntakeManualAssociations
            .SingleOrDefaultAsync(item => item.IntakeReceiptId == receiptId && item.IsActive))?.CaseId;
    }

    private static async Task AssertLinkedAsync(
        Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory,
        Guid receiptId,
        Guid? expectedCaseId,
        int expectedHistoryCount)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var association = await context.IntakeManualAssociations
            .SingleOrDefaultAsync(item => item.IntakeReceiptId == receiptId && item.IsActive);
        Assert.Equal(expectedCaseId, association?.CaseId);
        Assert.Equal(
            expectedHistoryCount,
            await context.IntakeMutationHistory.CountAsync(item => item.IntakeReceiptId == receiptId));
    }
}
