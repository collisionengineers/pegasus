using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.Triage;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;

namespace Pegasus.IntegrationTests;

[Trait("Category", "SqlServer")]
public sealed class AutomationIntakeParityIngressTests
{
    [Fact]
    public async Task UnidentifiedReceiptCanBeListedInspectedAndDownloadedThroughMcp()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var mcpFactory = WithAutomationMcp(factory);
        using var intakeClient = mcpFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost:7139")
        });
        using var client = mcpFactory.CreateClient();
        var upload = await IntakeWebDriver.UploadAndProcessAsync(
            mcpFactory,
            intakeClient,
            "unplaced.pdf",
            "application/pdf",
            IntakeTestEvidence.CreatePdf("Unplaced source text for the Unidentified queue."));
        await HoldAsUnidentifiedAsync(mcpFactory.Services, upload);

        var token = await RequestTokenAsync(client, "automation.intake");
        using var listResponse = await PostMcpAsync(client, token,
            ToolCallPayload(1, "pegasus_unidentified_list", new { }));
        var list = await ReadStructuredContentAsync(listResponse);
        Assert.Equal(50, list.GetProperty("limit").GetInt32());
        Assert.True(
            !list.TryGetProperty("nextCursor", out var nextCursor)
            || nextCursor.ValueKind == JsonValueKind.Null);
        var item = Assert.Single(list.GetProperty("items").EnumerateArray());
        var reference = item.GetProperty("reference").GetString();

        using var getResponse = await PostMcpAsync(client, token,
            ToolCallPayload(2, "pegasus_unidentified_get", new { reference }));
        var detail = await ReadStructuredContentAsync(getResponse);
        var source = Assert.Single(detail.GetProperty("sources").EnumerateArray());
        var receiptId = source.GetProperty("receiptId").GetGuid();

        // A PDF comes back as its page text, the way Claude's hosted connector
        // can take it; the structured half keeps identity, hash and URL.
        using var downloadResponse = await PostMcpAsync(client, token,
            ToolCallPayload(3, "pegasus_unidentified_source_download",
                new { reference, memberReceiptId = receiptId }));
        var (blocks, download) = await ReadToolResultAsync(downloadResponse);
        Assert.True(download.GetProperty("contentIncluded").GetBoolean());
        Assert.Equal("application/pdf", download.GetProperty("mediaType").GetString());
        Assert.Contains(
            blocks.EnumerateArray(),
            block => block.GetProperty("type").GetString() == "text"
                && block.GetProperty("text").GetString()!.Contains("Unplaced source text", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnreadablePdfSourceReturnsAuthorizedMetadataAndTheOriginalBytesByContentUrl()
    {
        using var factory = new IntakeWebApplicationFactory("Development", true);
        using var mcpFactory = WithAutomationMcp(factory);
        using var intakeClient = mcpFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost:7139")
        });
        using var client = mcpFactory.CreateClient();
        var content = Encoding.UTF8.GetBytes(new string('x', 2 * 1024));
        var upload = await IntakeWebDriver.UploadAndProcessAsync(
            mcpFactory,
            intakeClient,
            "oversized-corrupt.pdf",
            "application/pdf",
            content);
        await HoldAsUnidentifiedAsync(mcpFactory.Services, upload);

        var token = await RequestTokenAsync(client, "automation.intake");
        using var listResponse = await PostMcpAsync(client, token,
            ToolCallPayload(21, "pegasus_unidentified_list", new { }));
        var list = await ReadStructuredContentAsync(listResponse);
        var reference = Assert.Single(list.GetProperty("items").EnumerateArray())
            .GetProperty("reference")
            .GetString();
        using var detailResponse = await PostMcpAsync(client, token,
            ToolCallPayload(22, "pegasus_unidentified_get", new { reference }));
        var detail = await ReadStructuredContentAsync(detailResponse);
        var receiptId = Assert.Single(detail.GetProperty("sources").EnumerateArray())
            .GetProperty("receiptId")
            .GetGuid();

        using var downloadResponse = await PostMcpAsync(client, token,
            ToolCallPayload(23, "pegasus_unidentified_source_download",
                new { reference, memberReceiptId = receiptId, maxInlineBytes = 1024 }));
        var (blocks, download) = await ReadToolResultAsync(downloadResponse);

        // Bytes that are not a PDF cannot become text, so the client gets the
        // metadata, the reason, and the authenticated route to the original.
        Assert.False(download.GetProperty("contentIncluded").GetBoolean());
        Assert.Equal(content.Length, download.GetProperty("contentLength").GetInt64());
        Assert.Contains("could not be read", download.GetProperty("notice").GetString(), StringComparison.Ordinal);
        Assert.All(blocks.EnumerateArray(), block => Assert.Equal("text", block.GetProperty("type").GetString()));
        var contentUrl = download.GetProperty("contentUrl").GetString();
        Assert.Equal($"/automation/intake-sources/{receiptId:D}", contentUrl);

        using var streamRequest = new HttpRequestMessage(HttpMethod.Get, contentUrl);
        streamRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var streamed = await client.SendAsync(streamRequest);
        Assert.Equal(HttpStatusCode.OK, streamed.StatusCode);
        Assert.Equal(content, await streamed.Content.ReadAsByteArrayAsync());

        using var unauthenticated = await client.GetAsync(contentUrl);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        var wrongScopeToken = await RequestTokenAsync(client, "automation.cases");
        using var wrongScopeRequest = new HttpRequestMessage(HttpMethod.Get, contentUrl);
        wrongScopeRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", wrongScopeToken);
        using var wrongScope = await client.SendAsync(wrongScopeRequest);
        Assert.Equal(HttpStatusCode.Forbidden, wrongScope.StatusCode);
    }

    /// <summary>
    /// The Triage contract over real HTTP: the shared edit lease for a
    /// multi-step change, then every mutation with no lease token, each holding
    /// the Triage for its one command as staff changes do, including
    /// the merged finding, response-evidence and Case-link tools.
    /// </summary>
    [Fact]
    public async Task TriageUsesSharedCoreReadSourceAndLifecycleContractsThroughMcp()
    {
        using var factory = new IntakeWebApplicationFactory("Development", true);
        using var mcpFactory = WithAutomationMcp(factory);
        using var client = mcpFactory.CreateClient();
        var email = IntakeTestEvidence.CreateEmail(
            "triage-request.eml",
            "Triage Only Request\r\nClaimant Name: Triage Claimant\r\nClaim Number: TRIAGE-MCP\r\nVehicle Registration: AB12 CDE");
        _ = await MailboxIntakeTestData.SubmitAndProcessAsync(mcpFactory.Services, email);

        var token = await RequestTokenAsync(client, AllScopes);
        using (var toolsResponse = await PostMcpAsync(client, token, ToolsListPayload(9)))
        {
            using var toolsDocument = await ReadJsonRpcAsync(toolsResponse);
            var tools = toolsDocument.RootElement
                .GetProperty("result").GetProperty("tools").EnumerateArray()
                .Where(tool => tool.GetProperty("name").GetString() is
                    "pegasus_edit_begin" or "pegasus_edit_renew" or "pegasus_edit_end"
                    or "pegasus_triage_cancel" or "pegasus_triage_note_add")
                .ToDictionary(tool => tool.GetProperty("name").GetString()!);
            Assert.Equal(5, tools.Count);
            Assert.True(tools["pegasus_edit_begin"].GetProperty("inputSchema")
                .GetProperty("properties").TryGetProperty("recordKind", out _));
            Assert.True(tools["pegasus_edit_begin"].GetProperty("inputSchema")
                .GetProperty("properties").TryGetProperty("expectedVersion", out _));
            Assert.True(tools["pegasus_edit_renew"].GetProperty("inputSchema")
                .GetProperty("properties").TryGetProperty("editLeaseToken", out _));
            Assert.True(tools["pegasus_edit_end"].GetProperty("inputSchema")
                .GetProperty("properties").TryGetProperty("editLeaseToken", out _));
            Assert.True(tools["pegasus_triage_cancel"].GetProperty("inputSchema")
                .GetProperty("properties").TryGetProperty("editLeaseToken", out _));
            Assert.False(string.IsNullOrWhiteSpace(tools["pegasus_triage_cancel"].GetProperty("description").GetString()));

            // What a version does is in each tool's own text: a note is added whatever version
            // the caller read, and the other Triage tools fail closed on a stale one.
            var noteVersionText = tools["pegasus_triage_note_add"].GetProperty("inputSchema")
                .GetProperty("properties").GetProperty("expectedVersion").GetProperty("description").GetString()!;
            Assert.Equal(
                "The Triage version the caller observed. It is not checked: the note is added whatever the Triage's version is now. A retry sends the same value.",
                noteVersionText);
            var cancelVersionText = tools["pegasus_triage_cancel"].GetProperty("inputSchema")
                .GetProperty("properties").GetProperty("expectedVersion").GetProperty("description").GetString()!;
            Assert.Equal("The Triage version the caller observed; a stale value fails closed.", cancelVersionText);
        }
        using (var linkResponse = await PostMcpAsync(client, token, ToolsListPayload(11)))
        {
            using var linkDocument = await ReadJsonRpcAsync(linkResponse);
            var linkDescription = linkDocument.RootElement
                .GetProperty("result").GetProperty("tools").EnumerateArray()
                .Single(tool => tool.GetProperty("name").GetString() == "pegasus_triage_case_link")
                .GetProperty("description").GetString()!;
            // What a link does is in the description: the closure, the copied files, the finding fill and the unlink.
            Assert.Contains("Linking closes an open Triage", linkDescription, StringComparison.Ordinal);
            Assert.Contains("copies the Triage Case's current photographs, documents and correspondence", linkDescription, StringComparison.Ordinal);
            Assert.Contains("fills the Case's empty roadworthiness and repair outcome cells once", linkDescription, StringComparison.Ordinal);
            Assert.Contains("An unlink undoes nothing", linkDescription, StringComparison.Ordinal);
        }
        using var listResponse = await PostMcpAsync(client, token,
            ToolCallPayload(10, "pegasus_triage_list", new { limit = 10 }));
        var list = await ReadStructuredContentAsync(listResponse);
        Assert.Equal(10, list.GetProperty("limit").GetInt32());
        Assert.True(
            !list.TryGetProperty("nextCursor", out var nextCursor)
            || nextCursor.ValueKind == JsonValueKind.Null);
        var item = Assert.Single(list.GetProperty("items").EnumerateArray());
        var triageId = item.GetProperty("caseId").GetGuid();
        var version = item.GetProperty("version").GetInt64();

        // activeOnly is the Triage tab's three states: this Triage Case is still being worked.
        using (var active = await PostMcpAsync(client, token,
            ToolCallPayload(17, "pegasus_triage_list", new { activeOnly = true })))
        {
            Assert.Contains(
                (await ReadStructuredContentAsync(active)).GetProperty("items").EnumerateArray(),
                row => row.GetProperty("caseId").GetGuid() == triageId);
        }
        using (var both = await PostMcpAsync(client, token,
            ToolCallPayload(18, "pegasus_triage_list", new { activeOnly = true, state = "Open" })))
        {
            Assert.Contains("not both", await ReadErrorTextAsync(both), StringComparison.Ordinal);
        }

        // The exact t. reference finds the one Triage Case; another reference finds none.
        var triageReference = item.GetProperty("reference").GetString()!;
        using (var found = await PostMcpAsync(client, token,
            ToolCallPayload(12, "pegasus_triage_list", new { reference = triageReference + " " })))
        {
            Assert.Equal(
                triageId,
                Assert.Single((await ReadStructuredContentAsync(found)).GetProperty("items").EnumerateArray())
                    .GetProperty("caseId").GetGuid());
        }
        using (var none = await PostMcpAsync(client, token,
            ToolCallPayload(13, "pegasus_triage_list", new { reference = "t.NOSUCH00000" })))
        {
            Assert.Empty((await ReadStructuredContentAsync(none)).GetProperty("items").EnumerateArray());
        }

        // Case search lists Triage Cases only when asked and only under the Received files grant.
        using (var plain = await PostMcpAsync(client, token,
            ToolCallPayload(14, "pegasus_case_search", new { caseReference = triageReference })))
        {
            Assert.DoesNotContain(
                (await ReadStructuredContentAsync(plain)).GetProperty("items").EnumerateArray(),
                row => row.GetProperty("caseId").GetGuid() == triageId);
        }
        using (var included = await PostMcpAsync(client, token,
            ToolCallPayload(15, "pegasus_case_search", new { caseReference = triageReference, includeTriage = true })))
        {
            var row = Assert.Single(
                (await ReadStructuredContentAsync(included)).GetProperty("items").EnumerateArray(),
                candidate => candidate.GetProperty("caseId").GetGuid() == triageId);
            Assert.True(row.GetProperty("isTriage").GetBoolean());
            // A Triage Case has no Case stage; Core's unused default must not read as NotReady.
            Assert.True(!row.TryGetProperty("state", out var stage) || stage.ValueKind == JsonValueKind.Null);
            Assert.False(string.IsNullOrWhiteSpace(row.GetProperty("triageState").GetString()));
        }
        var casesOnlyToken = await RequestTokenAsync(client, "automation.cases");
        using (var refused = await PostMcpAsync(client, casesOnlyToken,
            ToolCallPayload(16, "pegasus_case_search", new { caseReference = triageReference, includeTriage = true })))
        {
            Assert.Contains("Received files grant", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        using (var sourceResponse = await PostMcpAsync(client, token,
            ToolCallPayload(11, "pegasus_triage_source_download", new { caseId = triageId })))
        {
            // The origin is the email itself, which is neither image, PDF nor
            // plain text: metadata and the authenticated route to its bytes.
            var (blocks, source) = await ReadToolResultAsync(sourceResponse);
            Assert.False(string.IsNullOrWhiteSpace(source.GetProperty("sha256").GetString()));
            var contentUrl = source.GetProperty("contentUrl").GetString();
            Assert.StartsWith("/automation/intake-sources/", contentUrl, StringComparison.Ordinal);
            Assert.NotEmpty(blocks.EnumerateArray());
            using var streamRequest = new HttpRequestMessage(HttpMethod.Get, contentUrl);
            streamRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var streamed = await client.SendAsync(streamRequest);
            Assert.Equal(HttpStatusCode.OK, streamed.StatusCode);
        }

        using var beginResponse = await PostMcpAsync(client, token,
            ToolCallPayload(13, "pegasus_edit_begin", new
            {
                recordKind = "Triage",
                recordId = triageId,
                expectedVersion = version,
                operationKey = "mcp:triage-edit-begin"
            }));
        var lease = await ReadStructuredContentAsync(beginResponse);
        var editLeaseToken = lease.GetProperty("editLeaseToken").GetString()!;
        Assert.Equal("Triage", lease.GetProperty("recordKind").GetString());
        Assert.Equal(version, lease.GetProperty("version").GetInt64());
        Assert.StartsWith("t.", lease.GetProperty("reference").GetString(), StringComparison.Ordinal);

        using var renewResponse = await PostMcpAsync(client, token,
            ToolCallPayload(14, "pegasus_edit_renew", new
            {
                recordKind = "Triage",
                recordId = triageId,
                editLeaseToken,
                operationKey = "mcp:triage-edit-renew"
            }));
        var renewedLease = await ReadStructuredContentAsync(renewResponse);
        Assert.Equal(editLeaseToken, renewedLease.GetProperty("editLeaseToken").GetString());
        Assert.Equal(version, renewedLease.GetProperty("version").GetInt64());
        Assert.True(renewedLease.GetProperty("expiresAtUtc").GetDateTimeOffset() > DateTimeOffset.UtcNow);

        var foreignToken = new string('f', 64);
        using (var foreignLeaseResponse = await PostMcpAsync(client, token,
            ToolCallPayload(15, "pegasus_triage_cancel", new
            {
                caseId = triageId,
                expectedVersion = version,
                editLeaseToken = foreignToken,
                reason = "No longer requires Triage.",
                operationKey = "mcp:triage-cancel-foreign-lease"
            })))
        {
            var foreignLease = await ReadErrorTextAsync(foreignLeaseResponse);
            Assert.DoesNotContain(foreignToken, foreignLease, StringComparison.Ordinal);
        }

        var cancelVersion = version;
        using var cancelResponse = await PostMcpAsync(client, token,
            ToolCallPayload(16, "pegasus_triage_cancel", new
            {
                caseId = triageId,
                expectedVersion = version,
                editLeaseToken,
                reason = "No longer requires Triage.",
                operationKey = "mcp:triage-cancel-test"
            }));
        var cancelled = await ReadStructuredContentAsync(cancelResponse);
        Assert.Equal("Cancelled", cancelled.GetProperty("detail")
            .GetProperty("record").GetProperty("state").GetString());
        Assert.Contains(cancelled.GetProperty("detail").GetProperty("history").EnumerateArray(),
            entry => entry.GetProperty("actor").GetString() == ClientId);
        version = cancelled.GetProperty("detail").GetProperty("record").GetProperty("version").GetInt64();

        // The cancel kept the Automation lease, so the token that made it ends it.
        using var endResponse = await PostMcpAsync(client, token,
            ToolCallPayload(18, "pegasus_edit_end", new
            {
                recordKind = "Triage",
                recordId = triageId,
                editLeaseToken,
                operationKey = "mcp:triage-edit-end"
            }));
        Assert.True((await ReadStructuredContentAsync(endResponse)).GetProperty("released").GetBoolean());

        var cancelledReplay = await MutateAsync(client, token, 118, "pegasus_triage_cancel", new
        { caseId = triageId, expectedVersion = cancelVersion, reason = "No longer requires Triage.", operationKey = "mcp:triage-cancel-test" });
        Assert.Equal(version, Version(cancelledReplay));
        Assert.Equal("Cancelled", State(cancelledReplay));

        // A Cancelled Triage Case has left the Triage tab (activeOnly) and is still found by state,
        // unfiltered, and by Case search, which then reads its real Triage state and no Case stage.
        using (var activeAfter = await PostMcpAsync(client, token,
            ToolCallPayload(120, "pegasus_triage_list", new { activeOnly = true })))
        {
            Assert.DoesNotContain(
                (await ReadStructuredContentAsync(activeAfter)).GetProperty("items").EnumerateArray(),
                row => row.GetProperty("caseId").GetGuid() == triageId);
        }
        using (var allAfter = await PostMcpAsync(client, token,
            ToolCallPayload(121, "pegasus_triage_list", new { })))
        {
            Assert.Contains(
                (await ReadStructuredContentAsync(allAfter)).GetProperty("items").EnumerateArray(),
                row => row.GetProperty("caseId").GetGuid() == triageId);
        }
        using (var searched = await PostMcpAsync(client, token,
            ToolCallPayload(122, "pegasus_case_search", new { caseReference = triageReference, includeTriage = true })))
        {
            var row = Assert.Single(
                (await ReadStructuredContentAsync(searched)).GetProperty("items").EnumerateArray(),
                candidate => candidate.GetProperty("caseId").GetGuid() == triageId);
            Assert.Equal("Cancelled", row.GetProperty("triageState").GetString());
            Assert.True(!row.TryGetProperty("state", out var stage) || stage.ValueKind == JsonValueKind.Null);
        }

        // From here no lease token is presented: each write holds the Triage
        // for its one command.
        var reopenVersion = version;
        var detail = await MutateAsync(client, token, 19, "pegasus_triage_reopen", new
        {
            caseId = triageId,
            expectedVersion = version,
            reason = "Reopened for the parity walk.",
            operationKey = "mcp:triage-reopen"
        });
        Assert.Equal("Open", State(detail));
        version = Version(detail);
        var reopenedReplay = await MutateAsync(client, token, 119, "pegasus_triage_reopen", new
        { caseId = triageId, expectedVersion = reopenVersion, reason = "Reopened for the parity walk.", operationKey = "mcp:triage-reopen" });
        Assert.Equal(version, Version(reopenedReplay));

        var awaitVersion = version;
        detail = await MutateAsync(client, token, 20, "pegasus_triage_await_information", new
        {
            caseId = triageId,
            expectedVersion = version,
            operationKey = "mcp:triage-await"
        });
        Assert.Equal("AwaitingInformation", State(detail));
        version = Version(detail);
        var awaitedReplay = await MutateAsync(client, token, 120, "pegasus_triage_await_information", new
        { caseId = triageId, expectedVersion = awaitVersion, operationKey = "mcp:triage-await" });
        Assert.Equal(version, Version(awaitedReplay));

        var findingVersion = version;
        detail = await MutateAsync(client, token, 21, "pegasus_triage_record_finding", new
        {
            caseId = triageId,
            expectedVersion = version,
            reason = "Vehicle inspected.",
            roadworthiness = "Roadworthy",
            operationKey = "mcp:triage-finding"
        });
        Assert.Equal("FindingRecorded", State(detail));
        var firstFinding = Assert.Single(detail.GetProperty("findings").EnumerateArray()).GetProperty("id").GetGuid();
        version = Version(detail);
        var findingReplay = await MutateAsync(client, token, 121, "pegasus_triage_record_finding", new
        { caseId = triageId, expectedVersion = findingVersion, reason = "Vehicle inspected.", roadworthiness = "Roadworthy", operationKey = "mcp:triage-finding" });
        Assert.Equal(version, Version(findingReplay));
        Assert.Single(findingReplay.GetProperty("findings").EnumerateArray());

        detail = await MutateAsync(client, token, 22, "pegasus_triage_record_finding", new
        {
            caseId = triageId,
            expectedVersion = version,
            reason = "Corrected after a second look.",
            roadworthiness = "Unroadworthy",
            assessment = "Repairable",
            supersedesFindingId = firstFinding,
            operationKey = "mcp:triage-supersede"
        });
        Assert.Equal(2, detail.GetProperty("findings").GetArrayLength());
        Assert.Contains(detail.GetProperty("findings").EnumerateArray(),
            finding => finding.TryGetProperty("supersedesFindingId", out var supersedes)
                && supersedes.ValueKind == JsonValueKind.String
                && supersedes.GetGuid() == firstFinding);
        version = Version(detail);

        // Response evidence: Link needs the poll outcome it answers; Unlink of
        // evidence never linked is the Core refusal, not a crash.
        using (var linkWithoutOutcome = await PostMcpAsync(client, token,
            ToolCallPayload(23, "pegasus_triage_response_evidence", new
            {
                caseId = triageId,
                expectedVersion = version,
                action = "Link",
                sentEvidenceId = Guid.NewGuid(),
                reason = "Response received.",
                operationKey = "mcp:triage-response-link-no-outcome"
            })))
        {
            Assert.Contains("pollOutcomeId", await ReadErrorTextAsync(linkWithoutOutcome), StringComparison.Ordinal);
        }
        using (var badAction = await PostMcpAsync(client, token,
            ToolCallPayload(24, "pegasus_triage_response_evidence", new
            {
                caseId = triageId,
                expectedVersion = version,
                action = "Attach",
                sentEvidenceId = Guid.NewGuid(),
                reason = "Response received.",
                operationKey = "mcp:triage-response-bad-action"
            })))
        {
            Assert.Contains("Link or Unlink", await ReadErrorTextAsync(badAction), StringComparison.Ordinal);
        }
        using (var unlinkUnknown = await PostMcpAsync(client, token,
            ToolCallPayload(25, "pegasus_triage_response_evidence", new
            {
                caseId = triageId,
                expectedVersion = version,
                action = "Unlink",
                sentEvidenceId = Guid.NewGuid(),
                reason = "Wrong evidence.",
                operationKey = "mcp:triage-response-unlink-unknown"
            })))
        {
            _ = await ReadErrorTextAsync(unlinkUnknown);
        }

        // Exact sent evidence and its reply-chain candidate, as the sent poll records them.
        await using var evidenceScope = mcpFactory.Services.CreateAsyncScope();
        var sentEvidence = await evidenceScope.ServiceProvider.GetRequiredService<IRecordSentEmailEvidence>().ExecuteAsync(
            new(triageId, version, "sent-item:automation-triage", "Triage response", ["recipient@example.test"],
                new string('c', 64), new DateTimeOffset(2031, 5, 6, 11, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2031, 5, 13, 11, 0, 0, TimeSpan.Zero), ClientId, "record-sent-automation-triage"),
            CancellationToken.None);
        var pollOutcomeId = Guid.NewGuid();
        var replyIdentity = sentEvidence.MessageIdentity.Replace("'", "''", StringComparison.Ordinal);
        await (await factory.DatabaseAsync).ExecuteAsync($"""
            INSERT INTO ApprovedSentPollStates (MailboxId, MailboxAddress, SentFolderIdentity, DueAtUtc)
            VALUES ('automation-triage', 'replies@example.test', 'sent-folder:automation-triage', '2031-05-06T10:00:00+00:00');
            INSERT INTO ApprovedSentPollOutcomes
                (Id, MailboxId, MailboxAddress, SourceOccurrenceIdentity, SourceSha256,
                 CurrentLocationIdentity, ObservationKind, SentFolderIdentity, ImmutableItemIdentity,
                 InternetMessageIdentity, ConversationIdentity, ReplyChainIdentity, InReplyToIdentitiesJson,
                 AuthoritativeCaseIdentitiesJson, SentAtUtc, MimeSha256, OutcomeKind, RelatedEvidenceId,
                 FailureCode, RecordedAtUtc, CursorAfterItem, OperationKey)
            VALUES ('{pollOutcomeId:D}', 'automation-triage', 'replies@example.test', 'source:automation-triage',
                '{new string('d', 64)}', 'sent-folder:automation-triage', 'Discovered', 'sent-folder:automation-triage',
                'immutable:automation-triage', '<reply-automation@example.test>', 'conversation:automation-triage',
                'chain:automation-triage', '["{replyIdentity}"]', '[]', '2031-05-06T12:00:00+00:00',
                '{new string('e', 64)}', 'Ambiguous', NULL, NULL, '2031-05-06T12:01:00+00:00',
                'cursor:automation-triage', 'poll:automation-triage');
            """);
        var linkVersion = version;
        var linkArgs = new { caseId = triageId, expectedVersion = linkVersion, action = "Link", sentEvidenceId = sentEvidence.Id,
            pollOutcomeId, reason = "Response received.", operationKey = "mcp:triage-response-link" };
        detail = await MutateAsync(client, token, 125, "pegasus_triage_response_evidence", linkArgs);
        version = Version(detail);
        Assert.Equal(version, Version(await MutateAsync(client, token, 126, "pegasus_triage_response_evidence", linkArgs)));
        var unlinkArgs = new { caseId = triageId, expectedVersion = version, action = "Unlink", sentEvidenceId = sentEvidence.Id,
            reason = "Wrong evidence.", operationKey = "mcp:triage-response-unlink" };
        detail = await MutateAsync(client, token, 127, "pegasus_triage_response_evidence", unlinkArgs);
        version = Version(detail);
        Assert.Equal(version, Version(await MutateAsync(client, token, 128, "pegasus_triage_response_evidence", unlinkArgs)));

        // Assignment and notes are the staff acts too. The assignee
        // is chosen from the enabled staff, never the acting client.
        using (var unassigned = await PostMcpAsync(client, token,
            ToolCallPayload(40, "pegasus_triage_assign", new
            {
                caseId = triageId,
                expectedVersion = version,
                action = "Unassign",
                operationKey = "mcp:triage-unassign-nobody"
            })))
        {
            Assert.Contains("not assigned", await ReadErrorTextAsync(unassigned), StringComparison.Ordinal);
        }
        using (var stranger = await PostMcpAsync(client, token,
            ToolCallPayload(41, "pegasus_triage_assign", new
            {
                caseId = triageId,
                expectedVersion = version,
                action = "Assign",
                assigneeId = Guid.NewGuid(),
                operationKey = "mcp:triage-assign-stranger"
            })))
        {
            Assert.Contains("enabled member of staff", await ReadErrorTextAsync(stranger), StringComparison.Ordinal);
        }

        var assigneeId = await CreateStaffAccountAsync(mcpFactory.Services, "triage.assignee");
        var assignmentVersion = version;
        detail = await MutateAsync(client, token, 42, "pegasus_triage_assign", new
        {
            caseId = triageId,
            expectedVersion = version,
            action = "Assign",
            assigneeId,
            operationKey = "mcp:triage-assign"
        });
        Assert.Equal(assigneeId, detail.GetProperty("record").GetProperty("assigneeId").GetGuid());
        version = Version(detail);

        var unassignmentVersion = version;
        detail = await MutateAsync(client, token, 43, "pegasus_triage_assign", new
        {
            caseId = triageId,
            expectedVersion = version,
            action = "Unassign",
            operationKey = "mcp:triage-unassign"
        });
        Assert.True(
            !detail.GetProperty("record").TryGetProperty("assigneeId", out var cleared)
            || cleared.ValueKind == JsonValueKind.Null);
        version = Version(detail);
        var assignReplay = await MutateAsync(client, token, 142, "pegasus_triage_assign", new
        {
            caseId = triageId, expectedVersion = assignmentVersion, action = "Assign", assigneeId,
            operationKey = "mcp:triage-assign"
        });
        Assert.Equal(version, Version(assignReplay));
        Assert.True(!assignReplay.GetProperty("record").TryGetProperty("assigneeId", out var replayAssignee)
            || replayAssignee.ValueKind == JsonValueKind.Null);
        var unassignReplay = await MutateAsync(client, token, 143, "pegasus_triage_assign", new
        {
            caseId = triageId, expectedVersion = unassignmentVersion, action = "Unassign",
            operationKey = "mcp:triage-unassign"
        });
        Assert.Equal(version, Version(unassignReplay));
        using (var changedAssignment = await PostMcpAsync(client, token, ToolCallPayload(146, "pegasus_triage_assign", new
        {
            caseId = triageId, expectedVersion = assignmentVersion, action = "Assign", assigneeId = Guid.NewGuid(),
            operationKey = "mcp:triage-assign"
        })))
        {
            Assert.Contains("with different inputs", await ReadErrorTextAsync(changedAssignment), StringComparison.Ordinal);
        }

        var noteVersion = version;
        detail = await MutateAsync(client, token, 44, "pegasus_triage_note_add", new
        {
            caseId = triageId,
            expectedVersion = version,
            note = "Repairer says the vehicle is off the road.",
            operationKey = "mcp:triage-note"
        });
        Assert.Contains(detail.GetProperty("history").EnumerateArray(),
            entry => entry.GetProperty("reason").GetString() == "Repairer says the vehicle is off the road."
                && entry.GetProperty("actor").GetString() == ClientId);
        version = Version(detail);
        using var heldScopeResponse = await PostMcpAsync(client, token, ToolCallPayload(144, "pegasus_edit_begin", new
        { recordKind = "Triage", recordId = triageId, expectedVersion = version, operationKey = "mcp:triage-replay-held" }));
        var heldScope = (await ReadStructuredContentAsync(heldScopeResponse)).GetProperty("editLeaseToken").GetString()!;
        var replayed = await MutateAsync(client, token, 45, "pegasus_triage_note_add", new
        {
            caseId = triageId, expectedVersion = noteVersion,
            note = "Repairer says the vehicle is off the road.", operationKey = "mcp:triage-note"
        });
        Assert.Equal(version, Version(replayed));
        Assert.Single(replayed.GetProperty("history").EnumerateArray(),
            entry => entry.GetProperty("reason").GetString() == "Repairer says the vehicle is off the road.");
        using (var releaseHeld = await PostMcpAsync(client, token, ToolCallPayload(145, "pegasus_edit_end", new
        { recordKind = "Triage", recordId = triageId, editLeaseToken = heldScope, operationKey = "mcp:triage-replay-release" })))
        {
            Assert.True((await ReadStructuredContentAsync(releaseHeld)).GetProperty("released").GetBoolean());
        }
        using (var changed = await PostMcpAsync(client, token, ToolCallPayload(46, "pegasus_triage_note_add", new
        {
            caseId = triageId, expectedVersion = noteVersion,
            note = "Changed note.", operationKey = "mcp:triage-note"
        })))
        {
            Assert.Contains("with different inputs", await ReadErrorTextAsync(changed), StringComparison.Ordinal);
        }
        // A note takes no edit scope and leaves the version alone, so one lands while somebody edits.
        Assert.Equal(noteVersion, version);
        var colleague = ActionActor.Staff(assigneeId, [StaffRole.Engineer]);
        var editing = await RecordEditTestDriver.ClaimAsAsync(
            mcpFactory, EditScopeKind.Triage, triageId, colleague, version);
        detail = await MutateAsync(client, token, 47, "pegasus_triage_note_add", new
        {
            caseId = triageId, expectedVersion = noteVersion,
            note = "New note.", operationKey = "mcp:triage-note-while-edited"
        });
        Assert.Equal(version, Version(detail));
        Assert.Contains(detail.GetProperty("history").EnumerateArray(),
            entry => entry.GetProperty("reason").GetString() == "New note.");
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IEditScopeLeases>().ReleaseAsync(
                new(EditScopeKind.Triage, triageId, colleague, "colleague-triage-release", editing.Token),
                CancellationToken.None);
        }

        var completeVersion = version;
        detail = await MutateAsync(client, token, 29, "pegasus_triage_complete", new
        {
            caseId = triageId,
            expectedVersion = version,
            operationKey = "mcp:triage-complete"
        });
        Assert.Equal("Completed", State(detail));
        var staleVersion = version;
        version = Version(detail);
        var completeReplay = await MutateAsync(client, token, 129, "pegasus_triage_complete", new
        { caseId = triageId, expectedVersion = completeVersion, operationKey = "mcp:triage-complete" });
        Assert.Equal(version, Version(completeReplay));
        Assert.Single(completeReplay.GetProperty("history").EnumerateArray(),
            entry => entry.GetProperty("reason").GetString() == "Repairer says the vehicle is off the road.");

        // A link closes an open Triage; this one is already
        // Completed, so linking and unlinking leave it as it is.
        // Linking the Triage to an instruction Case changes both records, so
        // both leases are held for the one command and both versions checked.
        // Accepting the instruction may itself touch the Triage (the system
        // matches arriving instructions to open Triage), so the versions are
        // re-read as any caller would, and the walk flips whatever link exists.
        var instructionCaseId = await SeedAcceptedCaseAsync(mcpFactory);
        using (var current = await PostMcpAsync(client, token,
            ToolCallPayload(26, "pegasus_triage_get", new { caseId = triageId })))
        {
            detail = (await ReadStructuredContentAsync(current)).GetProperty("detail");
        }
        version = Version(detail);
        var alreadyLinked = LinkedCase(detail) == instructionCaseId;
        var linkTriageVersion = version;
        var linkCaseVersion = await GetWorkflowVersionAsync(mcpFactory, instructionCaseId);

        detail = await MutateAsync(client, token, 27, "pegasus_triage_case_link", new
        {
            caseId = triageId,
            instructionCaseId,
            action = alreadyLinked ? "Unlink" : "Link",
            expectedTriageVersion = version,
            expectedCaseVersion = linkCaseVersion,
            reason = "Same vehicle as the instruction.",
            // A blank Case token means none was given: the tool holds the Case lease for this command.
            caseEditLeaseToken = "  ",
            operationKey = "mcp:triage-case-link-first"
        });
        Assert.Equal(alreadyLinked ? null : instructionCaseId, LinkedCase(detail));
        version = Version(detail);
        var linkReplay = await MutateAsync(client, token, 127, "pegasus_triage_case_link", new
        {
            caseId = triageId,
            instructionCaseId,
            action = alreadyLinked ? "Unlink" : "Link",
            expectedTriageVersion = linkTriageVersion,
            expectedCaseVersion = linkCaseVersion,
            reason = "Same vehicle as the instruction.",
            operationKey = "mcp:triage-case-link-first"
        });
        Assert.Equal(version, Version(linkReplay));
        Assert.Equal(LinkedCase(detail), LinkedCase(linkReplay));
        using (var changedLink = await PostMcpAsync(client, token, ToolCallPayload(128, "pegasus_triage_case_link", new
        {
            caseId = triageId,
            instructionCaseId,
            action = alreadyLinked ? "Unlink" : "Link",
            expectedTriageVersion = linkTriageVersion,
            expectedCaseVersion = linkCaseVersion,
            reason = "Changed reason.",
            operationKey = "mcp:triage-case-link-first"
        })))
        {
            Assert.Contains("with different inputs", await ReadErrorTextAsync(changedLink), StringComparison.Ordinal);
        }
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseWorkflows WHERE CaseId = '{instructionCaseId:D}' AND EditLeaseHolderKind IS NULL"));

        var secondTriageVersion = version;
        var secondCaseVersion = await GetWorkflowVersionAsync(mcpFactory, instructionCaseId);
        detail = await MutateAsync(client, token, 28, "pegasus_triage_case_link", new
        {
            caseId = triageId,
            instructionCaseId,
            action = alreadyLinked ? "Link" : "Unlink",
            expectedTriageVersion = version,
            expectedCaseVersion = secondCaseVersion,
            reason = "Put back as it was.",
            operationKey = "mcp:triage-case-link-second"
        });
        Assert.Equal(alreadyLinked ? instructionCaseId : null, LinkedCase(detail));
        version = Version(detail);
        var secondReplay = await MutateAsync(client, token, 130, "pegasus_triage_case_link", new
        {
            caseId = triageId,
            instructionCaseId,
            action = alreadyLinked ? "Link" : "Unlink",
            expectedTriageVersion = secondTriageVersion,
            expectedCaseVersion = secondCaseVersion,
            reason = "Put back as it was.",
            operationKey = "mcp:triage-case-link-second"
        });
        Assert.Equal(version, Version(secondReplay));
        Assert.Equal(LinkedCase(detail), LinkedCase(secondReplay));

        using var getResponse = await PostMcpAsync(client, token,
            ToolCallPayload(30, "pegasus_triage_get", new { caseId = triageId }));
        var fetched = await ReadStructuredContentAsync(getResponse);
        Assert.Equal("Completed", State(fetched.GetProperty("detail")));
        Assert.Contains(fetched.GetProperty("detail").GetProperty("history").EnumerateArray(),
            entry => entry.GetProperty("actor").GetString() == ClientId);

        // A stale version is refused before anything moves.
        using (var stale = await PostMcpAsync(client, token,
            ToolCallPayload(31, "pegasus_triage_reopen", new
            {
                caseId = triageId,
                expectedVersion = staleVersion,
                reason = "Stale.",
                operationKey = "mcp:triage-reopen-stale"
            })))
        {
            _ = await ReadErrorTextAsync(stale);
        }
    }

    /// <summary>
    /// A request that is wrong in itself is refused with its own sentence before
    /// any edit scope is claimed: a colleague holding the Triage must not hide it
    /// behind a conflict.
    /// </summary>
    [Fact]
    public async Task ATriageRequestThatIsWrongInItselfIsRefusedBeforeAnyScopeIsClaimed()
    {
        using var factory = new IntakeWebApplicationFactory("Development", true);
        using var mcpFactory = WithAutomationMcp(factory);
        using var client = mcpFactory.CreateClient();
        var email = IntakeTestEvidence.CreateEmail(
            "triage-request.eml",
            "Triage Only Request\r\nClaimant Name: Triage Claimant\r\nClaim Number: TRIAGE-BEFORE-CLAIM\r\nVehicle Registration: AB12 CDE");
        _ = await MailboxIntakeTestData.SubmitAndProcessAsync(mcpFactory.Services, email);

        var token = await RequestTokenAsync(client, AllScopes);
        Guid triageId;
        long version;
        using (var listed = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_triage_list", new { limit = 10 })))
        {
            var item = Assert.Single((await ReadStructuredContentAsync(listed)).GetProperty("items").EnumerateArray());
            triageId = item.GetProperty("caseId").GetGuid();
            version = item.GetProperty("version").GetInt64();
        }

        var colleagueId = await CreateStaffAccountAsync(mcpFactory.Services, "triage.colleague");
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            _ = await scope.ServiceProvider.GetRequiredService<IEditScopeLeases>().ClaimAsync(
                new(EditScopeKind.Triage, triageId, version, ActionActor.Staff(colleagueId, [StaffRole.Engineer]), "colleague-triage-scope"),
                CancellationToken.None);
        }

        async Task<string> RefusalAsync(int rpcId, string tool, object arguments)
        {
            using var response = await PostMcpAsync(client, token, ToolCallPayload(rpcId, tool, arguments));
            return await ReadErrorTextAsync(response);
        }

        // A correct write meets the colleague's scope: that is the refusal the others must not become.
        var conflict = await RefusalAsync(2, "pegasus_triage_assign", new
        {
            caseId = triageId, expectedVersion = version, action = "Assign", assigneeId = colleagueId,
            operationKey = "mcp:triage-before-claim-control"
        });
        Assert.Contains("is currently being edited by another actor.", conflict, StringComparison.Ordinal);
        Assert.Contains(triageId.ToString("D"), conflict, StringComparison.Ordinal);

        Assert.Contains("Unassign takes no assigneeId.", await RefusalAsync(3, "pegasus_triage_assign", new
        {
            caseId = triageId, expectedVersion = version, action = "Unassign", assigneeId = colleagueId,
            operationKey = "mcp:triage-before-claim-unassign"
        }), StringComparison.Ordinal);
        Assert.Contains("Assign needs assigneeId.", await RefusalAsync(4, "pegasus_triage_assign", new
        {
            caseId = triageId, expectedVersion = version, action = "Assign",
            operationKey = "mcp:triage-before-claim-assign"
        }), StringComparison.Ordinal);
        Assert.Contains("The assignee is not an enabled member of staff.", await RefusalAsync(5, "pegasus_triage_assign", new
        {
            caseId = triageId, expectedVersion = version, action = "Assign", assigneeId = Guid.NewGuid(),
            operationKey = "mcp:triage-before-claim-stranger"
        }), StringComparison.Ordinal);
        Assert.Contains("A reason is required.", await RefusalAsync(6, "pegasus_triage_case_link", new
        {
            caseId = triageId, instructionCaseId = Guid.NewGuid(), action = "Link", expectedTriageVersion = version,
            expectedCaseVersion = 0, reason = " ", operationKey = "mcp:triage-before-claim-link"
        }), StringComparison.Ordinal);
        Assert.Contains("A non-empty instruction Case identifier is required.", await RefusalAsync(9, "pegasus_triage_case_link", new
        {
            caseId = triageId, instructionCaseId = Guid.Empty, action = "Link", expectedTriageVersion = version,
            expectedCaseVersion = 0, reason = "Same vehicle.", operationKey = "mcp:triage-before-claim-empty-case"
        }), StringComparison.Ordinal);
        Assert.Contains("A finding to supersede is required.", await RefusalAsync(10, "pegasus_triage_record_finding", new
        {
            caseId = triageId, expectedVersion = version, reason = "Vehicle inspected.",
            roadworthiness = "Roadworthy", supersedesFindingId = Guid.Empty,
            operationKey = "mcp:triage-before-claim-empty-supersede"
        }), StringComparison.Ordinal);
        Assert.Contains("pollOutcomeId", await RefusalAsync(7, "pegasus_triage_response_evidence", new
        {
            caseId = triageId, expectedVersion = version, action = "Link", sentEvidenceId = Guid.NewGuid(),
            reason = "Response received.", operationKey = "mcp:triage-before-claim-evidence"
        }), StringComparison.Ordinal);
        Assert.Contains("At least one triage finding is required.", await RefusalAsync(8, "pegasus_triage_record_finding", new
        {
            caseId = triageId, expectedVersion = version, reason = "Vehicle inspected.",
            operationKey = "mcp:triage-before-claim-finding"
        }), StringComparison.Ordinal);
    }

    private static async Task<JsonElement> MutateAsync(
        HttpClient client,
        string token,
        int rpcId,
        string tool,
        object arguments)
    {
        using var response = await PostMcpAsync(client, token, ToolCallPayload(rpcId, tool, arguments));
        return (await ReadStructuredContentAsync(response)).GetProperty("detail");
    }

    private static async Task<Guid> CreateStaffAccountAsync(IServiceProvider services, string userName)
    {
        await using var scope = services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<PegasusIdentityUser>>();
        var user = new PegasusIdentityUser
        {
            Id = Guid.NewGuid(),
            UserName = userName,
            IsEnabled = true,
            MustChangePassword = false
        };
        Assert.True((await users.CreateAsync(user)).Succeeded);
        Assert.True((await users.AddToRoleAsync(user, StaffRole.Engineer.ToString())).Succeeded);
        return user.Id;
    }

    private static string State(JsonElement detail) =>
        detail.GetProperty("record").GetProperty("state").GetString()!;

    private static long Version(JsonElement detail) =>
        detail.GetProperty("record").GetProperty("version").GetInt64();

    private static Guid? LinkedCase(JsonElement detail) =>
        detail.GetProperty("record").TryGetProperty("linkedInstructionCaseId", out var linked)
            && linked.ValueKind == JsonValueKind.String
            ? linked.GetGuid()
            : null;

    /// <summary>
    /// Only images become Unidentified through intake (operator, 13 October
    /// 2026), so an uploaded PDF is held here directly, through the same
    /// registration request intake builds: these tests are about how the
    /// automation surface reads and downloads an item's PDF source.
    /// </summary>
    private static async Task HoldAsUnidentifiedAsync(IServiceProvider services, UploadResult upload)
    {
        await using var scope = services.CreateAsyncScope();
        var receipt = Assert.IsType<IntakeReceipt>(await scope.ServiceProvider
            .GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(IntakeWebDriver.ReceiptId(upload), CancellationToken.None));
        await scope.ServiceProvider.GetRequiredService<IRegisterUnidentified>().ExecuteAsync(
            ProcessIntake.BuildUnidentifiedRegistrationRequest(receipt),
            CancellationToken.None);
    }
}
