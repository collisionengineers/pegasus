using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Text.Json;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Operations;
using Pegasus.Core.Reports;
using Pegasus.Core.Triage;
using Pegasus.Infrastructure.Persistence;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;
using static Pegasus.IntegrationTests.DesktopSignInTestSupport;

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
    private const string Sending = "automation.send";
    private const string SendingAndMail = "automation.send automation.mail";
    private const string Claims = "claims@collisionengineers.example";
    private const string Other = "chaser@collisionengineers.example";
    private const string Qdos = "QDOS";

    private static readonly ApprovedMailboxRouteScope[] Outgoing = [ApprovedMailboxRouteScope.Outgoing];
    private static readonly string[] HandlerTo = ["handler@principal.example"];

    [Fact]
    public async Task InstructionMessageDetailsRequireMailForReportAndChaser()
    {
        var mail = new RecordingStaffMailSend();
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var host = WithMailSend(factory, mail, Holding("mcp-report-instruction", Claims));
        var caseId = await SeedAcceptedCaseAsync(host);
        await AutomationCaseLifecycleIngressTests.SeedConfirmedAssessmentReportAsync(host, caseId);
        var messageId = await AutomationSendIngressTests.SeedRetainedMessageAsync(host, "mcp-report-instruction", Claims);
        await using (var scope = host.Services.CreateAsyncScope())
        await using (var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync())
        {
            var receiptId = (await db.Cases.SingleAsync(item => item.Id == caseId)).OriginIntakeReceiptId!.Value;
            var receipt = await db.IntakeReceipts.SingleAsync(item => item.Id == receiptId);
            receipt.SourceChannel = "mailbox";
            var message = await db.RetainedMailboxMessages.SingleAsync(item => item.Id == messageId);
            message.ExternalReceiptToken = receipt.ExternalReceiptToken;
            message.CcAddressesJson = "[\"copy@principal.example\"]";
            await db.SaveChangesAsync();
        }
        using var client = host.CreateClient();
        var sending = await RequestTokenAsync(client, Sending);
        var both = await RequestTokenAsync(client, SendingAndMail);
        foreach (var mode in new[] { "report", "chaser" })
        {
            using (var response = await PostMcpAsync(client, sending, ToolCallPayload(1, "pegasus_send_prepare", new { mode, caseId })))
            {
                var result = await ReadStructuredContentAsync(response);
                Assert.Equal(JsonValueKind.Null, result.GetProperty("subject").ValueKind);
                if (mode == "report")
                {
                    Assert.Equal(JsonValueKind.Null, result.GetProperty("to").ValueKind);
                    Assert.Equal(JsonValueKind.Null, result.GetProperty("cc").ValueKind);
                    Assert.Equal(JsonValueKind.Null, result.GetProperty("report").GetProperty("removed").ValueKind);
                    Assert.Equal(JsonValueKind.Null, result.GetProperty("report").GetProperty("excluded").ValueKind);
                }
            }
            using (var response = await PostMcpAsync(client, both, ToolCallPayload(2, "pegasus_send_prepare", new { mode, caseId })))
            {
                var result = await ReadStructuredContentAsync(response);
                Assert.Equal("Re: The labour rate", result.GetProperty("subject").GetString());
                if (mode == "report")
                {
                    Assert.Equal(JsonValueKind.Array, result.GetProperty("to").ValueKind);
                    Assert.Equal(JsonValueKind.Array, result.GetProperty("cc").ValueKind);
                }
            }
        }
        Assert.Empty(mail.Commands);
    }

    [Fact]
    public async Task ReplyToStaffForwardOutsideInstructionsKeepsItsForwardPrefix()
    {
        var mail = new RecordingStaffMailSend();
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var host = WithMailSend(factory, mail, Holding("forward-outside-instructions", Other));
        var caseId = await SeedAcceptedCaseAsync(host);
        var messageId = await AutomationSendIngressTests.SeedRetainedMessageAsync(host, "forward-outside-instructions", Other);
        await using (var scope = host.Services.CreateAsyncScope())
        await using (var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync())
        {
            var receiptId = (await db.Cases.SingleAsync(item => item.Id == caseId)).OriginIntakeReceiptId!.Value;
            var receipt = await db.IntakeReceipts.SingleAsync(item => item.Id == receiptId);
            receipt.SourceChannel = "mailbox";
            var message = await db.RetainedMailboxMessages.SingleAsync(item => item.Id == messageId);
            message.ExternalReceiptToken = receipt.ExternalReceiptToken;
            message.Subject = "FW: The labour rate";
            message.SenderAddress = "staff@collisionengineers.co.uk";
            var route = await db.IntakeMailRouteDecisions.SingleOrDefaultAsync(item => item.IntakeReceiptId == receiptId);
            if (route is null)
            {
                route = new IntakeMailRouteDecisionEntity
                {
                    IntakeReceiptId = receiptId, Disposition = "accepted", PredicatesJson = "[]", Reason = "test",
                    PolicyKey = "test", PolicyVersion = 1, TransportIdentitiesJson = "[]", OriginalIdentitiesJson = "[]"
                };
                db.IntakeMailRouteDecisions.Add(route);
            }
            route.EffectiveSenderAddress = "handler@principal.example";
            await db.SaveChangesAsync();
        }
        using var client = host.CreateClient();
        var token = await RequestTokenAsync(client, SendingAndMail);
        using var response = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_send_prepare", new
        {
            mode = "reply", caseId, messageId
        }));
        Assert.Equal("Re: FW: The labour rate", (await ReadStructuredContentAsync(response)).GetProperty("subject").GetString());
    }

    [Fact]
    public async Task AReportsPlanAndSendersAreReadWithoutSending()
    {
        var mail = new RecordingStaffMailSend();
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithMailSend(factory, mail);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        var generationId = await AutomationCaseLifecycleIngressTests.SeedConfirmedAssessmentReportAsync(mcpFactory, caseId);
        await SetDefaultSenderAsync(mcpFactory, Claims);

        // The Principal's rules require the vehicle images document: the plan names it, and the send is refused while it is missing.
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            var principal = await db.Principals.SingleAsync(item => item.Code == Qdos);
            principal.ReportSendingRulesJson = EfOrganizationAdministration.ToReportSendingJson(new PrincipalReportSendingRules(
                [
                    new(ReportSendingActionKind.ReplyAll),
                    new(ReportSendingActionKind.Attach, File: ReportSendingFile.VehicleImagesDocument)
                ],
                []));
            await db.SaveChangesAsync();
        }

        var caseVersion = await GetWorkflowVersionAsync(mcpFactory, caseId);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, SendingAndMail);
        var casesOnly = await RequestTokenAsync(client, CasesOnly);

        // The dialogue is the send's: a grant without Sending does not reach it.
        using (var refused = await PostMcpAsync(client, casesOnly, ToolCallPayload(1, "pegasus_send_prepare", new { mode = "report", caseId })))
        {
            await AssertScopeDeniedAsync(refused, "automation.send");
        }

        // From is a default, not a rule: the default sender is listed first, the other mailbox after it.
        using (var prepared = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_send_prepare", new { mode = "report", caseId })))
        {
            var result = await ReadStructuredContentAsync(prepared);
            Assert.Equal("report", result.GetProperty("mode").GetString());
            Assert.Equal(caseId, result.GetProperty("caseId").GetGuid());
            Assert.Equal(caseVersion, result.GetProperty("caseVersion").GetInt64());
            var from = result.GetProperty("fromMailboxes").EnumerateArray().ToArray();
            Assert.Equal(2, from.Length);
            Assert.Equal(Claims, from[0].GetProperty("address").GetString());
            Assert.True(from[0].GetProperty("isDefault").GetBoolean());
            Assert.Equal(Other, from[1].GetProperty("address").GetString());
            Assert.False(from[1].GetProperty("isDefault").GetBoolean());
            Assert.False(string.IsNullOrWhiteSpace(result.GetProperty("subject").GetString()));
            Assert.Empty(result.GetProperty("attachments").EnumerateArray());
            Assert.True(result.GetProperty("acceptsTo").GetBoolean());
            Assert.True(result.GetProperty("acceptsCc").GetBoolean());
            Assert.Equal(JsonValueKind.Null, result.GetProperty("message").ValueKind);
            _ = result.GetProperty("to").GetArrayLength();
            _ = result.GetProperty("cc").GetArrayLength();

            // The plan is the page's: the report can be sent, its required companion is missing, and the send would be refused.
            var report = result.GetProperty("report");
            Assert.Equal("current", report.GetProperty("work").GetString());
            Assert.Equal(generationId, report.GetProperty("generationId").GetGuid());
            Assert.Equal(1, report.GetProperty("generationVersion").GetInt64());
            Assert.True(report.GetProperty("sendable").GetBoolean());
            var document = Assert.Single(report.GetProperty("documents").EnumerateArray());
            Assert.Equal(nameof(CaseReportArtifactKind.AssessmentReport), document.GetProperty("kind").GetString());
            Assert.Equal("Stored", document.GetProperty("filing").GetString());
            Assert.True(document.GetProperty("sendable").GetBoolean());
            Assert.Equal(nameof(CaseReportArtifactKind.ImagePack), Assert.Single(report.GetProperty("requiredCompanions").EnumerateArray()).GetString());
            Assert.Equal(nameof(CaseReportArtifactKind.ImagePack), Assert.Single(report.GetProperty("missingCompanions").EnumerateArray()).GetString());
            foreach (var list in new[] { "filedEstimates", "offeredFiles", "removed", "excluded", "warnings", "holds", "afterSendTasks" })
            {
                _ = report.GetProperty(list).GetArrayLength();
            }

            Assert.Equal(JsonValueKind.Null, result.GetProperty("messageId").ValueKind);
            Assert.Equal(JsonValueKind.Null, result.GetProperty("holdsOpenQuery").ValueKind);
            Assert.Equal(JsonValueKind.Null, result.GetProperty("triageReply").ValueKind);
        }

        // The companion, once generated and confirmed, is no longer missing.
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            var documentId = Guid.NewGuid();
            var versionId = Guid.NewGuid();
            db.Set<CaseDocumentEntity>().Add(new CaseDocumentEntity
            {
                Id = documentId, CaseId = caseId, Ordinal = 2,
                SourceOccurrenceIdentity = $"send-prepare-image-pack:{generationId:N}"
            });
            db.Set<DocumentVersionEntity>().Add(new DocumentVersionEntity
            {
                Id = versionId, DocumentId = documentId, Version = 1,
                FileName = "image-pack.pdf", MediaType = "application/pdf", ContentLength = 10,
                Sha256 = new string('b', 64), BoxFileId = $"file-{versionId:N}",
                BoxVersionId = $"version-{versionId:N}", CustodyStatus = DocumentCustodyStatus.Confirmed,
                CreatedAtUtc = DateTimeOffset.UtcNow, CreatedBy = ClientId, IsCurrent = true
            });
            db.Set<GeneratedCaseArtifactEntity>().Add(new GeneratedCaseArtifactEntity
            {
                Id = Guid.NewGuid(),
                GenerationId = generationId,
                VersionId = versionId,
                Kind = nameof(CaseReportArtifactKind.ImagePack),
                Sha256 = new string('b', 64),
                State = nameof(CaseReportArtifactStatus.Confirmed),
                OperationKey = $"send-prepare-image-pack:{generationId:N}"
            });
            await db.SaveChangesAsync();
        }

        using (var prepared = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_send_prepare", new { mode = "report", caseId })))
        {
            var report = (await ReadStructuredContentAsync(prepared)).GetProperty("report");
            Assert.Empty(report.GetProperty("missingCompanions").EnumerateArray());
            Assert.Equal(2, report.GetProperty("documents").GetArrayLength());
        }

        foreach (var (arguments, refusal) in new (object, string)[]
        {
            (new { mode = "report", caseId, generationId = Guid.NewGuid() }, "The generation is not a report generation of this work."),
            (new { mode = "chaser", caseId, work = "current" }, "work and generationId apply to report."),
            (new { mode = "letter", caseId }, "The mode must be one of: report, chaser, reply, reply_all, forward, triage_reply."),
            (new { mode = "triage_reply", caseId }, "The Triage record was not found.")
        })
        {
            using var refused = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_send_prepare", arguments));
            Assert.Contains(refusal, await RefusalAsync(refused), StringComparison.Ordinal);
        }

        Assert.Empty(mail.Commands);
    }

    [Fact]
    public async Task EachMailSendsDialogueStartsAsItsComposerDoesAgainstTheCaseTheCallerNames()
    {
        var mail = new RecordingStaffMailSend();
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithMailSend(factory, mail, Holding("mcp-send-prepare-b", Other));
        var caseA = await SeedAcceptedCaseAsync(mcpFactory);
        var caseB = await SeedAcceptedCaseAsync(mcpFactory);
        const long versionA = 7;
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE CaseWorkflows SET Version = {versionA} WHERE CaseId = {caseA}");
        }

        await SetDefaultSenderAsync(mcpFactory, Claims);

        // A message no Case holds, in a mailbox that cannot send from here; and a message of Case B that holds an open query on B,
        // in the mailbox B's send answers from.
        var unfiled = await AutomationSendIngressTests.SeedRetainedMessageAsync(mcpFactory, "mcp-send-prepare-unfiled", Claims);
        var caseBMessage = await AutomationSendIngressTests.SeedRetainedMessageAsync(mcpFactory, "mcp-send-prepare-b", Other);
        await AutomationSendIngressTests.OpenQueryOnMessageAsync(mcpFactory, caseB, caseBMessage);
        var versionB = await GetWorkflowVersionAsync(mcpFactory, caseB);

        using var client = mcpFactory.CreateClient();
        var sending = await RequestTokenAsync(client, Sending);
        var sendingAndMail = await RequestTokenAsync(client, SendingAndMail);
        var rpc = 0;

        // A chaser: the Case's senders and version; with no instruction e-mail to answer, the registration and claimant name the subject
        // and the chaser's template is the message, as Send chaser prefills them. The caller names To.
        using (var prepared = await PostMcpAsync(client, sending, ToolCallPayload(++rpc, "pegasus_send_prepare", new { mode = "chaser", caseId = caseA })))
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
            Assert.Equal(JsonValueKind.Null, result.GetProperty("cc").ValueKind);
            Assert.Equal(JsonValueKind.Null, result.GetProperty("report").ValueKind);
            Assert.Equal(JsonValueKind.Null, result.GetProperty("triageReply").ValueKind);
        }

        // A reply to a message no Case holds is filed against the Case the caller names, at that Case's version.
        // The message's subject and recipients are carried only for a caller holding the Mail scope.
        using (var prepared = await PostMcpAsync(client, sending, ToolCallPayload(++rpc, "pegasus_send_prepare", new { mode = "reply", caseId = caseA, messageId = unfiled })))
        {
            var result = await ReadStructuredContentAsync(prepared);
            Assert.Equal("reply", result.GetProperty("mode").GetString());
            Assert.Equal(caseA, result.GetProperty("caseId").GetGuid());
            Assert.Equal(versionA, result.GetProperty("caseVersion").GetInt64());
            Assert.Equal(unfiled, result.GetProperty("messageId").GetGuid());
            Assert.Equal(JsonValueKind.Null, result.GetProperty("subject").ValueKind);
            Assert.Equal(JsonValueKind.Null, result.GetProperty("to").ValueKind);
            Assert.Equal(JsonValueKind.Null, result.GetProperty("cc").ValueKind);
            Assert.Equal(JsonValueKind.Null, result.GetProperty("recipientsForMailbox").ValueKind);
            Assert.False(result.GetProperty("holdsOpenQuery").GetBoolean());
            Assert.False(result.GetProperty("acceptsTo").GetBoolean());
            Assert.False(result.GetProperty("acceptsCc").GetBoolean());

            // No mailbox here holds the message and it has no Case: no default is named.
            Assert.Equal(2, result.GetProperty("fromMailboxes").GetArrayLength());
        }

        using (var prepared = await PostMcpAsync(client, sendingAndMail, ToolCallPayload(++rpc, "pegasus_send_prepare", new { mode = "reply", caseId = caseA, messageId = unfiled })))
        {
            var result = await ReadStructuredContentAsync(prepared);
            Assert.Equal("Re: The labour rate", result.GetProperty("subject").GetString());
            Assert.Single(result.GetProperty("to").EnumerateArray());
            Assert.Empty(result.GetProperty("cc").EnumerateArray());
        }

        // The open query asked about is the named Case's: Case A is asked, and the message's query is on B.
        // The default sender is the mailbox holding the message, as From's rule is.
        using (var prepared = await PostMcpAsync(client, sendingAndMail, ToolCallPayload(++rpc, "pegasus_send_prepare", new { mode = "reply", caseId = caseA, messageId = caseBMessage })))
        {
            var result = await ReadStructuredContentAsync(prepared);
            Assert.Equal(versionA, result.GetProperty("caseVersion").GetInt64());
            Assert.False(result.GetProperty("holdsOpenQuery").GetBoolean());
            var from = result.GetProperty("fromMailboxes").EnumerateArray().ToArray();
            Assert.Equal(Other, from[0].GetProperty("address").GetString());
            Assert.True(from[0].GetProperty("isDefault").GetBoolean());
            Assert.Single(result.GetProperty("to").EnumerateArray());
        }

        using (var prepared = await PostMcpAsync(client, sendingAndMail, ToolCallPayload(++rpc, "pegasus_send_prepare", new { mode = "reply", caseId = caseB, messageId = caseBMessage })))
        {
            var result = await ReadStructuredContentAsync(prepared);
            Assert.Equal(versionB, result.GetProperty("caseVersion").GetInt64());
            Assert.Equal(caseBMessage, result.GetProperty("messageId").GetGuid());
            Assert.Single(result.GetProperty("to").EnumerateArray());
            Assert.Equal("Re: The labour rate", result.GetProperty("subject").GetString());
            Assert.True(result.GetProperty("holdsOpenQuery").GetBoolean());
        }

        // Reply all adds the original's To less the sending mailbox, here the mailbox holding the message, which the result names.
        using (var prepared = await PostMcpAsync(client, sendingAndMail, ToolCallPayload(++rpc, "pegasus_send_prepare", new { mode = "reply_all", caseId = caseB, messageId = caseBMessage })))
        {
            var result = await ReadStructuredContentAsync(prepared);
            Assert.Single(result.GetProperty("to").EnumerateArray());
            Assert.Empty(result.GetProperty("cc").EnumerateArray());
            Assert.Equal(Other, result.GetProperty("recipientsForMailbox").GetString());
            Assert.True(result.GetProperty("holdsOpenQuery").GetBoolean());
        }

        // Forward leaves the holding mailbox, alone: here the mailbox that holds the message can send. The named Case gives the version.
        using (var prepared = await PostMcpAsync(client, sendingAndMail, ToolCallPayload(++rpc, "pegasus_send_prepare", new { mode = "forward", caseId = caseA, messageId = caseBMessage })))
        {
            var result = await ReadStructuredContentAsync(prepared);
            Assert.Equal(versionA, result.GetProperty("caseVersion").GetInt64());
            var holding = Assert.Single(result.GetProperty("fromMailboxes").EnumerateArray());
            Assert.Equal(Other, holding.GetProperty("address").GetString());
            Assert.True(holding.GetProperty("isDefault").GetBoolean());
            Assert.Equal("Fwd: The labour rate", result.GetProperty("subject").GetString());
            Assert.True(result.GetProperty("acceptsTo").GetBoolean());
            Assert.Equal(JsonValueKind.Null, result.GetProperty("message").ValueKind);
            Assert.Equal(JsonValueKind.Null, result.GetProperty("to").ValueKind);
            Assert.Equal(caseBMessage, result.GetProperty("messageId").GetGuid());
            Assert.Equal(JsonValueKind.Null, result.GetProperty("holdsOpenQuery").ValueKind);
        }

        // Forward shows only while the holding mailbox can send: with none, no mailbox is offered.
        using (var prepared = await PostMcpAsync(client, sendingAndMail, ToolCallPayload(++rpc, "pegasus_send_prepare", new { mode = "forward", caseId = caseA, messageId = unfiled })))
        {
            var result = await ReadStructuredContentAsync(prepared);
            Assert.Empty(result.GetProperty("fromMailboxes").EnumerateArray());
            Assert.Equal("Fwd: The labour rate", result.GetProperty("subject").GetString());
        }

        foreach (var (arguments, refusal) in new (object, string)[]
        {
            (new { mode = "reply", caseId = caseA }, "reply needs messageId."),
            (new { mode = "reply", caseId = caseA, messageId = Guid.NewGuid() }, "The retained message was not found."),
            (new { mode = "chaser", caseId = caseA, messageId = caseBMessage }, "chaser takes no messageId.")
        })
        {
            using var refused = await PostMcpAsync(client, sending, ToolCallPayload(++rpc, "pegasus_send_prepare", arguments));
            Assert.Contains(refusal, await RefusalAsync(refused), StringComparison.Ordinal);
        }

        Assert.Empty(mail.Commands);
    }

    [Fact]
    public async Task CompletedTriageOffersItsOutcomeTemplateOnlyWhileTheComposerIsAvailable()
    {
        const string graphId = "mcp-completed-triage";
        const string address = "completed-triage@collisionengineers.example";
        var mail = new RecordingStaffMailSend();
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var host = WithMailSend(factory, mail, Holding(graphId, address));
        await using (var scope = host.Services.CreateAsyncScope())
        await using (var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync())
        {
            await TestMailboxId.EnsureApprovedAsync(db, graphId, address, SeedUtcNow.AddDays(-1));
            await db.SaveChangesAsync();
        }
        var triage = await QdosTriageIntegrationTests.SeedMailboxTriageAsync(host, mailboxAddress: address);
        var findingId = Guid.NewGuid();
        string registration;
        await using (var scope = host.Services.CreateAsyncScope())
        await using (var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync())
        {
            var record = await db.Triage.SingleAsync(item => item.CaseId == triage.TriageCaseId);
            record.State = "completed";
            registration = record.NormalizedVehicleRegistration;
            db.TriageFindings.Add(new TriageFindingEntity
            {
                Id = findingId, TriageCaseId = triage.TriageCaseId, Roadworthiness = "unroadworthy",
                Assessment = "total_loss", Actor = "test", OperationKey = "test:triage-finding",
                Reason = "Reviewed assessment", RecordedAtUtc = SeedUtcNow
            });
            await db.SaveChangesAsync();
        }
        var finding = new TriageFinding(findingId, triage.TriageCaseId, RoadworthinessFinding.Unroadworthy,
            AssessmentFinding.TotalLoss, null, "test", "test:triage-finding", "Reviewed assessment", SeedUtcNow);
        var expected = EmailTemplates.Render(EmailTemplates.DefaultBody(EmailTemplatePurpose.TriageOutcomeReply),
            new TriageOutcomeReply(registration, finding).Values());
        using var client = host.CreateClient();
        var token = await RequestTokenAsync(client, SendingAndMail);
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_send_prepare", new { mode = "triage_reply", caseId = triage.TriageCaseId })))
        {
            var result = await ReadStructuredContentAsync(response);
            Assert.Equal(expected, result.GetProperty("message").GetString());
            Assert.True(result.GetProperty("triageReply").GetProperty("offered").GetBoolean());
        }
        mail.Seed(ActionActor.Automation(ClientId), new StaffMailOperation(
            Guid.NewGuid(), StaffMailState.Sending, StaffMailAttemptStage.Send, 1, SeedUtcNow, SeedUtcNow, null, null,
            TestMailboxId.From(graphId), 3, new string('A', 64), null, null,
            StaffMailPurpose.TriageOutcomeReply, triage.TriageCaseId, 1, triage.RetainedMessageId));
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_send_prepare", new { mode = "triage_reply", caseId = triage.TriageCaseId })))
        {
            var result = await ReadStructuredContentAsync(response);
            Assert.Equal(JsonValueKind.Null, result.GetProperty("message").ValueKind);
            Assert.False(result.GetProperty("triageReply").GetProperty("offered").GetBoolean());
        }
    }

    [Fact]
    public async Task ATriageReplyIsPreparedAsItsPageStartsItAndNotOfferedOnceASendIsInFlight()
    {
        const string graphId = "mcp-send-prepare-triage";
        const string address = "triage-prepare@collisionengineers.example";
        var mail = new RecordingStaffMailSend();
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithMailSend(factory, mail, Holding(graphId, address));
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            // The Triage's request arrived in the mailbox the send answers from.
            await using var context = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            await TestMailboxId.EnsureApprovedAsync(context, graphId, address, SeedUtcNow.AddDays(-1));
            await context.SaveChangesAsync();
        }

        var triage = await QdosTriageIntegrationTests.SeedMailboxTriageAsync(mcpFactory, mailboxAddress: address);
        mail.Seed(ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]), new StaffMailOperation(
            Guid.NewGuid(), StaffMailState.Sending, StaffMailAttemptStage.Send, 1, SeedUtcNow, SeedUtcNow, null, null,
            TestMailboxId.From(graphId), 3, new string('A', 64), null, null,
            StaffMailPurpose.TriageChaser, triage.TriageCaseId, 1, triage.RetainedMessageId));
        using var client = mcpFactory.CreateClient();
        var sending = await RequestTokenAsync(client, Sending);
        var sendingAndMail = await RequestTokenAsync(client, SendingAndMail);
        var rpc = 0;

        // An open Triage offers its chaser, from the mailbox its request arrived in, until its outcome is recorded.
        using (var prepared = await PostMcpAsync(client, sendingAndMail, ToolCallPayload(++rpc, "pegasus_send_prepare", new { mode = "triage_reply", caseId = triage.TriageCaseId })))
        {
            var result = await ReadStructuredContentAsync(prepared);
            Assert.Equal("triage_reply", result.GetProperty("mode").GetString());
            Assert.Equal(triage.TriageCaseId, result.GetProperty("caseId").GetGuid());
            Assert.Equal(triage.Version, result.GetProperty("caseVersion").GetInt64());
            Assert.Equal(triage.RetainedMessageId, result.GetProperty("messageId").GetGuid());
            Assert.Equal("Re: Originating triage subject", result.GetProperty("subject").GetString());
            Assert.NotEmpty(result.GetProperty("to").EnumerateArray());
            _ = result.GetProperty("attachments").GetArrayLength();
            Assert.Equal(address, result.GetProperty("fromMailboxes").EnumerateArray().First().GetProperty("address").GetString());
            var reply = result.GetProperty("triageReply");
            Assert.Equal(nameof(StaffMailPurpose.TriageChaser), reply.GetProperty("purpose").GetString());
            Assert.False(reply.GetProperty("outcomeReplySent").GetBoolean());
            Assert.True(reply.GetProperty("offered").GetBoolean());
            Assert.Equal(JsonValueKind.Null, reply.GetProperty("operationId").ValueKind);
        }

        // Without the Mail scope the message's subject and recipients are not carried; what the send needs still is.
        using (var prepared = await PostMcpAsync(client, sending, ToolCallPayload(++rpc, "pegasus_send_prepare", new { mode = "triage_reply", caseId = triage.TriageCaseId })))
        {
            var result = await ReadStructuredContentAsync(prepared);
            Assert.Equal(JsonValueKind.Null, result.GetProperty("subject").ValueKind);
            Assert.Equal(JsonValueKind.Null, result.GetProperty("to").ValueKind);
            Assert.True(result.GetProperty("triageReply").GetProperty("offered").GetBoolean());
        }

        // The reply is sent through the mail tool; while that send is in flight the composer is not offered.
        using (var sent = await PostMcpAsync(client, sending, ToolCallPayload(++rpc, "pegasus_mail_send", new
        {
            mode = "triage_reply", caseId = triage.TriageCaseId, expectedVersion = triage.Version,
            subject = "Re: Originating triage subject", body = "Please supply the requested details.", operationKey = "mcp:send-prepare-triage"
        })))
        {
            Assert.Equal(nameof(StaffMailState.Submitted), (await ReadStructuredContentAsync(sent)).GetProperty("state").GetString());
        }

        using (var prepared = await PostMcpAsync(client, sending, ToolCallPayload(++rpc, "pegasus_send_prepare", new { mode = "triage_reply", caseId = triage.TriageCaseId })))
        {
            var reply = (await ReadStructuredContentAsync(prepared)).GetProperty("triageReply");
            Assert.False(reply.GetProperty("offered").GetBoolean());
            Assert.Equal(nameof(StaffMailPurpose.TriageChaser), reply.GetProperty("purpose").GetString());
            Assert.Equal(mail.LastOperationId, reply.GetProperty("operationId").GetGuid());
            Assert.Equal(nameof(StaffMailState.Submitted), reply.GetProperty("operationState").GetString());
        }

        Assert.Single(mail.Commands);
    }

    [Fact]
    public async Task ASendOperationIsReadByItsMakerOnlyAndNeverResent()
    {
        var mail = new RecordingStaffMailSend();
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var host = WithRecordingSend(WithDesktopSignIn(factory), mail);
        var caseId = await SeedAcceptedCaseAsync(host);
        using var client = host.CreateClient();
        var token = await RequestTokenAsync(client, Sending);
        var casesOnly = await RequestTokenAsync(client, CasesOnly);
        var version = await GetWorkflowVersionAsync(host, caseId);

        // A send made through the mail tool: its operation, read back by its maker, is Submitted and not yet sent.
        using (var sent = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_mail_send", new
        {
            mode = "chaser", caseId, expectedVersion = version, operationKey = "mcp:send-prepare-chaser",
            subject = "Images", body = "Please send the images.", to = HandlerTo, fromMailbox = Claims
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

            // An operation is answered to the sender who made it: another caller is told it is not found.
            using var desktop = CreateConnector(host);
            var (staffId, staffToken) = await SignedInStaffAsync(host, desktop, "send-status-reader", StaffRole.Engineer);
            using (var other = await PostMcpAsync(desktop, staffToken, ToolCallPayload(3, "pegasus_send_status", new { operationId })))
            {
                Assert.Contains("The send operation was not found.", await RefusalAsync(other), StringComparison.Ordinal);
            }

            var own = mail.Seed(ActionActor.Staff(staffId, [StaffRole.Engineer]), new StaffMailOperation(
                Guid.NewGuid(), StaffMailState.Sent, StaffMailAttemptStage.ObserveSent, 3, SeedUtcNow, SeedUtcNow, SeedUtcNow, null,
                mail.LastMailboxId, 3, new string('A', 64), null, null, StaffMailPurpose.CaseReport, caseId, 1, null));
            using (var mine = await PostMcpAsync(desktop, staffToken, ToolCallPayload(4, "pegasus_send_status", new { operationId = own.Id })))
            {
                var mineResult = await ReadStructuredContentAsync(mine);
                Assert.Equal("Sent", mineResult.GetProperty("state").GetString());
                Assert.Equal("Its exact Sent item was matched", mineResult.GetProperty("meaning").GetString());
            }
        }

        // The status read is the send's: a grant without Sending does not reach it.
        using (var refused = await PostMcpAsync(client, casesOnly, ToolCallPayload(5, "pegasus_send_status", new { operationId = mail.LastOperationId })))
        {
            await AssertScopeDeniedAsync(refused, "automation.send");
        }

        // A stop proved to be before the send: nothing was sent, and the same send may be made again at once.
        var stopped = mail.Seed(ActionActor.Automation(ClientId), new StaffMailOperation(
            Guid.NewGuid(), StaffMailState.Failed, StaffMailAttemptStage.CreateDraft, 2, SeedUtcNow, null, null,
            StaffMailFailureCodes.PreSendFailed, mail.LastMailboxId, 3, new string('A', 64), null, null,
            StaffMailPurpose.CaseReport, caseId, 1, null));
        using (var status = await PostMcpAsync(client, token, ToolCallPayload(6, "pegasus_send_status", new { operationId = stopped.Id })))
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
        var unknown = mail.Seed(ActionActor.Automation(ClientId), new StaffMailOperation(
            Guid.NewGuid(), StaffMailState.Unknown, StaffMailAttemptStage.Send, 4, SeedUtcNow, SeedUtcNow, null,
            "provider_outcome_unknown", mail.LastMailboxId, 3, new string('A', 64), SeedUtcNow, null,
            StaffMailPurpose.GeneralCorrespondence, caseId, 1, null));
        using (var status = await PostMcpAsync(client, token, ToolCallPayload(7, "pegasus_send_status", new { operationId = unknown.Id })))
        {
            var result = await ReadStructuredContentAsync(status);
            Assert.Equal("Unknown", result.GetProperty("state").GetString());
            Assert.Equal("Ambiguous answer to the send itself (server error, 408, 429, time-out)", result.GetProperty("meaning").GetString());
            Assert.Equal(nameof(StaffMailAttemptStage.Send), result.GetProperty("attemptStage").GetString());
            Assert.Equal("provider_outcome_unknown", result.GetProperty("failureCode").GetString());
            Assert.Equal(JsonValueKind.Null, result.GetProperty("failureReason").ValueKind);
            Assert.False(result.GetProperty("maySendAgain").GetBoolean());
        }

        using (var missing = await PostMcpAsync(client, token, ToolCallPayload(8, "pegasus_send_status", new { operationId = Guid.NewGuid() })))
        {
            Assert.Contains("The send operation was not found.", await RefusalAsync(missing), StringComparison.Ordinal);
        }

        Assert.Single(mail.Commands);
    }

    /// <summary>An Outgoing mailbox that can send, at the address given.</summary>
    /// <summary>
    /// Only a Triage Case is told to use triage_reply (#2990), and triage_reply
    /// is refused for a cancelled Triage and for one opened from no e-mail.
    /// </summary>
    [Fact]
    public async Task ATriageCaseIsRefusedWhatATriageDoesNotSend()
    {
        const string graphId = "mcp-send-prepare-triage-refusals";
        const string address = "triage-refusals@collisionengineers.example";
        const string triageCaseRefusal = "a Triage Case is answered with triage_reply.";
        var mail = new RecordingStaffMailSend();
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithMailSend(factory, mail, Holding(graphId, address));
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var context = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            await TestMailboxId.EnsureApprovedAsync(context, graphId, address, SeedUtcNow.AddDays(-1));
            await context.SaveChangesAsync();
        }

        var triage = await QdosTriageIntegrationTests.SeedMailboxTriageAsync(mcpFactory, mailboxAddress: address);
        var caseId = triage.TriageCaseId;
        var messageId = triage.RetainedMessageId;
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, Sending);
        var rpc = 0;

        async Task RefusedAsync(string tool, object arguments, string refusal)
        {
            using var refused = await PostMcpAsync(client, token, ToolCallPayload(++rpc, tool, arguments));
            Assert.Contains(refusal, await RefusalAsync(refused), StringComparison.Ordinal);
        }

        await RefusedAsync("pegasus_send_prepare", new { mode = "chaser", caseId }, triageCaseRefusal);
        await RefusedAsync("pegasus_send_prepare", new { mode = "reply", caseId, messageId }, triageCaseRefusal);
        await RefusedAsync("pegasus_send_prepare", new { mode = "reply_all", caseId, messageId }, triageCaseRefusal);
        await RefusedAsync("pegasus_send_prepare", new { mode = "forward", caseId, messageId }, triageCaseRefusal);
        await RefusedAsync(
            "pegasus_mail_send",
            new
            {
                mode = "chaser", caseId, expectedVersion = 0, subject = "Images", body = "Please send the images.",
                operationKey = "mcp:triage-as-instruction", to = new[] { "handler@principal.example" }, fromMailbox = address
            },
            triageCaseRefusal);
        await RefusedAsync("pegasus_send_prepare", new { mode = "chaser", caseId = Guid.NewGuid() }, "The case was not found.");

        var database = await factory.DatabaseAsync;
        await database.ExecuteAsync($"UPDATE Triage SET State = N'cancelled' WHERE CaseId = '{caseId:D}'");
        await RefusedAsync("pegasus_send_prepare", new { mode = "triage_reply", caseId }, "A cancelled Triage takes no reply.");
        await database.ExecuteAsync(
            "UPDATE Triage SET OriginReceiptId = NULL, SourceChannel = NULL, ExternalReceiptToken = NULL, "
            + $"SourceHash = NULL, EvaluationRevisionId = NULL WHERE CaseId = '{caseId:D}'");
        await RefusedAsync("pegasus_send_prepare", new { mode = "triage_reply", caseId }, "this Triage has none.");

        Assert.Empty(mail.Commands);
    }

    /// <summary>
    /// A Case whose reference newer ones contain is an instruction Case like any
    /// other (#2990).
    /// </summary>
    [Fact]
    public async Task ACaseWhoseReferenceNewerOnesContainIsPreparedAndSent()
    {
        var mail = new RecordingStaffMailSend();
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithMailSend(factory, mail);
        var older = await SeedAcceptedCaseAsync(mcpFactory);
        var newer = await SeedAcceptedCaseAsync(mcpFactory);
        var newest = await SeedAcceptedCaseAsync(mcpFactory);
        var database = await factory.DatabaseAsync;
        foreach (var (caseId, suffix) in new[] { (newer, 1), (newest, 2) })
        {
            await database.ExecuteAsync(
                $"UPDATE Cases SET Reference = CONCAT((SELECT Reference FROM Cases WHERE Id = '{older:D}'), '{suffix}') "
                + $"WHERE Id = '{caseId:D}'");
        }
        var version = await GetWorkflowVersionAsync(mcpFactory, older);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, Sending);

        using (var prepared = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_send_prepare", new { mode = "chaser", caseId = older })))
        {
            Assert.Equal(older, (await ReadStructuredContentAsync(prepared)).GetProperty("caseId").GetGuid());
        }
        using (var sent = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_mail_send", new
        {
            mode = "chaser", caseId = older, expectedVersion = version, subject = "Images", body = "Please send the images.",
            operationKey = "mcp:contained-reference", to = new[] { "handler@principal.example" }, fromMailbox = Claims
        })))
        {
            _ = await ReadStructuredContentAsync(sent);
        }

        Assert.Equal(older, Assert.Single(mail.Commands).ContextId);
    }

    private static ApprovedMailbox Mailbox(string address) => new(
        Guid.NewGuid(), address, Outgoing, "graph-mailbox", "inbox", "sent-items",
        IdentityIsBound: true, ActivatedAtUtc: SeedUtcNow, Version: 1, Generation: 3);

    /// <summary>The mailbox a retained message seeded under <paramref name="graphId"/> is held in: the one its page forwards from.</summary>
    private static ApprovedMailbox Holding(string graphId, string address) =>
        Mailbox(address) with { Id = TestMailboxId.From(graphId) };

    /// <summary>The test host with two Outgoing mailboxes, any holding mailboxes, and a staff send that records its operations.</summary>
    private static WebApplicationFactory<Program> WithMailSend(
        IntakeWebApplicationFactory factory,
        RecordingStaffMailSend mail,
        params ApprovedMailbox[] holding)
    {
        ApprovedMailbox[] mailboxes =
        [
            .. new[] { Other, Claims }.Where(address => !holding.Any(mailbox =>
                string.Equals(mailbox.Address, address, StringComparison.OrdinalIgnoreCase))).Select(Mailbox),
            .. holding
        ];
        return WithRecordingSend(WithAutomationMcp(factory), mail, mailboxes);
    }

    private static WebApplicationFactory<Program> WithRecordingSend(
        WebApplicationFactory<Program> host,
        RecordingStaffMailSend mail,
        ApprovedMailbox[]? mailboxes = null)
    {
        mailboxes ??= [Mailbox(Other), Mailbox(Claims)];
        return host.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IStaffMailSend>();
                services.AddSingleton<IStaffMailSend>(mail);
                services.RemoveAll<IApprovedMailboxStore>();
                services.AddSingleton<IApprovedMailboxStore>(new FixedMailboxes(mailboxes));
            }));
    }

    /// <summary>Makes the given address the seeded Principal's Send from, so it is its Cases' default sender.</summary>
    private static async Task SetDefaultSenderAsync(WebApplicationFactory<Program> factory, string address)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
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

    /// <summary>
    /// A staff send that records each operation under its sender, as the store
    /// does, and answers it back by its identifier to that sender alone.
    /// </summary>
    private sealed class RecordingStaffMailSend : IStaffMailSend
    {
        private readonly Dictionary<(string Sender, Guid Id), StaffMailOperation> operations = [];
        private readonly List<StaffMailSendCommand> commands = [];

        /// <summary>The identifier of the mailbox the last send left from.</summary>
        public Guid LastMailboxId { get; private set; }

        /// <summary>The identifier of the last operation a send returned.</summary>
        public Guid LastOperationId { get; private set; }

        public IReadOnlyList<StaffMailSendCommand> Commands => commands;

        public StaffMailOperation Seed(ActionActor actor, StaffMailOperation operation)
        {
            operations[(actor.SubjectId, operation.Id)] = operation;
            return operation;
        }

        public Task<StaffMailOperation> SendAsync(StaffMailSendCommand command, CancellationToken cancellationToken)
        {
            commands.Add(command);
            LastMailboxId = command.ApprovedMailboxId;
            var operation = new StaffMailOperation(
                Guid.NewGuid(), StaffMailState.Submitted, StaffMailAttemptStage.ObserveSent, 5, SeedUtcNow, SeedUtcNow, null, null,
                command.ApprovedMailboxId, command.ExpectedMailboxGeneration, new string('A', 64), null, null,
                command.Purpose, command.ContextId, 1, command.OriginalMessage?.RetainedMessageId);
            LastOperationId = operation.Id;
            return Task.FromResult(Seed(command.Actor, operation));
        }

        public Task<StaffMailOperation?> GetAsync(ActionActor actor, Guid operationId, CancellationToken cancellationToken) =>
            Task.FromResult(operations.GetValueOrDefault((actor.SubjectId, operationId)));

        public Task<StaffMailOperation?> GetLatestForOriginalAsync(ActionActor actor, Guid retainedMessageId, CancellationToken cancellationToken) =>
            Task.FromResult(operations
                .Where(pair => pair.Key.Sender == actor.SubjectId && pair.Value.OriginalRetainedMessageId == retainedMessageId
                    && pair.Value.Purpose != StaffMailPurpose.CaseReport)
                .Select(pair => pair.Value)
                .OrderBy(operation => !StaffMailOperations.IsActive(operation))
                .ThenByDescending(operation => operation.PreparedAtUtc)
                .ThenByDescending(operation => operation.Id)
                .FirstOrDefault());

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
