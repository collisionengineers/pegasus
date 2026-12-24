using System.Net;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.AiWork;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.WhatsApp;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Authentication;
using Pegasus.Web.Presentation;

namespace Pegasus.IntegrationTests;

/// <summary>
/// v26 Unidentified record (received file D2, D5): the record hosts what the
/// removed received-file page did. Close with reason moves the item under the
/// Cases list's Closed filter with its reason; Reopen brings it back; the page
/// links to no receipt page.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class UnidentifiedRecordWebTests
{
    [Fact]
    public async Task TheRecordLinksToNoReceiptPage()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var (receiptId, itemId, _) = await SeedOpenItemAsync(factory, UnidentifiedReasonCode.UnreadableOrCorruptContent);

        var html = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");

        Assert.DoesNotContain("data-record-kind", html, StringComparison.Ordinal);
        Assert.Contains("data-unidentified-state=\"open\"", html, StringComparison.Ordinal);
        // The changes themselves wait for Edit.
        Assert.DoesNotContain("data-unidentified-action=\"close\"", html, StringComparison.Ordinal);
        Assert.Contains("data-record-edit-form", html, StringComparison.Ordinal);
        // Back to Cases opens Unassigned Images on its open Unidentified items.
        Assert.Contains("href=\"/Cases?tab=unassigned&amp;show=unidentified\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain($"href=\"/Received/{receiptId:D}/Source\"", html, StringComparison.Ordinal);
        Assert.Contains("data-unidentified-source-unavailable", html, StringComparison.Ordinal);
        Assert.DoesNotContain("View file", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CasesListSourceMatchesTheOriginChannelOnOpenAndClosedUnidentifiedItems()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine("AB12CDE", confidence: 0.5));
        using var client = IntakeWebDriver.CreateClient(factory);
        var (_, itemId, _) = await SeedOpenItemAsync(
            factory,
            UnidentifiedReasonCode.NoUsableIdentification,
            channel: IntakeSourceChannel.Mailbox,
            evidence: [new(
                IntakeEvidenceSource.Subject,
                IntakeEvidenceStrength.Strong,
                IntakeEvidenceFinding.Information,
                "subject",
                "Claim photographs")]);

        var details = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");
        var openList = await IntakeWebDriver.GetHtmlAsync(
            client,
            $"/Cases?tab=unassigned&show=unidentified&selected={itemId:D}");
        Assert.Contains("E-mail", details, StringComparison.Ordinal);
        Assert.Contains("data-cases-detail=\"Unidentified\"", openList, StringComparison.Ordinal);
        Assert.Matches("<dt>Source</dt><dd[^>]*>E-mail</dd>", openList);
        Assert.Matches("<dt>Subject</dt><dd[^>]*>Claim photographs</dd>", openList);
        AssertSourceCell(openList, itemId, "E-mail");

        await CloseItemAsync(factory, itemId);

        var closedList = await IntakeWebDriver.GetHtmlAsync(
            client,
            $"/Cases?tab=unassigned&show=closed&selected={itemId:D}");
        Assert.Matches("<dt>Source</dt><dd[^>]*>E-mail</dd>", closedList);
        AssertSourceCell(closedList, itemId, "E-mail");

        var (_, senderOnlyItemId, _) = await SeedOpenItemAsync(
            factory,
            UnidentifiedReasonCode.NoUsableIdentification,
            channel: IntakeSourceChannel.Mailbox,
            senderAddress: "sender-only@example.test");
        var senderOnlyList = await IntakeWebDriver.GetHtmlAsync(
            client,
            $"/Cases?tab=unassigned&show=unidentified&selected={senderOnlyItemId:D}");
        Assert.Matches("<dt>Sender</dt><dd[^>]*>sender-only@example\\.test</dd>", senderOnlyList);
        AssertSourceCell(senderOnlyList, senderOnlyItemId, "E-mail");

        var (uploadItemId, _) = await UploadUnidentifiedImageAsync(factory, client);
        var uploadDetails = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{uploadItemId:D}");
        var uploadList = await IntakeWebDriver.GetHtmlAsync(
            client,
            $"/Cases?tab=unassigned&show=unidentified&selected={uploadItemId:D}");
        Assert.Contains("<dt>Source</dt><dd>Manual upload</dd>", uploadDetails, StringComparison.Ordinal);
        Assert.Matches("<dt>Source</dt><dd[^>]*>Manual upload</dd>", uploadList);
        Assert.Matches("<dt>File</dt><dd[^>]*>vehicle\\.png</dd>", uploadList);

        var groupId = Guid.NewGuid();
        var groupItemId = await SeedGroupItemAsync(factory, groupId, IntakeSourceChannel.WhatsApp);
        var groupDetails = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{groupItemId:D}");
        var groupList = await IntakeWebDriver.GetHtmlAsync(
            client,
            $"/Cases?tab=unassigned&show=unidentified&selected={groupItemId:D}");
        Assert.Contains("<dt>Source</dt><dd>WhatsApp</dd>", groupDetails, StringComparison.Ordinal);
        Assert.Matches("<dt>Source</dt><dd[^>]*>WhatsApp</dd>", groupList);
        AssertSourceCell(groupList, groupItemId, "WhatsApp");

        await CloseItemAsync(factory, groupItemId);
        var closedGroupList = await IntakeWebDriver.GetHtmlAsync(
            client,
            $"/Cases?tab=unassigned&show=closed&selected={groupItemId:D}");
        AssertSourceCell(closedGroupList, groupItemId, "WhatsApp");

        var uploadGroupItemId = await SeedGroupItemAsync(
            factory,
            Guid.NewGuid(),
            IntakeSourceChannel.ManualUpload);
        var uploadGroupDetails = await IntakeWebDriver.GetHtmlAsync(
            client,
            $"/Unidentified/{uploadGroupItemId:D}");
        var uploadGroupList = await IntakeWebDriver.GetHtmlAsync(
            client,
            $"/Cases?tab=unassigned&show=unidentified&selected={uploadGroupItemId:D}");
        Assert.Contains("<dt>Source</dt><dd>Manual upload</dd>", uploadGroupDetails, StringComparison.Ordinal);
        Assert.Matches("<dt>Source</dt><dd[^>]*>Manual upload</dd>", uploadGroupList);
    }

    [Fact]
    public async Task CloseWithReasonListsTheItemUnderClosedAndReopenBringsItBack()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var (_, itemId, reference) = await SeedOpenItemAsync(factory, UnidentifiedReasonCode.UnreadableOrCorruptContent);
        var address = $"/Unidentified/{itemId:D}";
        var original = await IntakeWebDriver.GetHtmlAsync(client, address);
        Assert.Contains("data-record-note-form", original, StringComparison.Ordinal);
        Assert.Contains("Nothing here yet.", original, StringComparison.Ordinal);
        Assert.DoesNotContain("No retained correspondence is associated with this Case.", original, StringComparison.Ordinal);
        using var added = await PostAsync(client, address + "?handler=AddNote", new()
        {
            ["note"] = "Awaiting the correct claim number.",
            ["operationKey"] = Guid.NewGuid().ToString("N")
        });
        Assert.Equal(HttpStatusCode.Redirect, added.StatusCode);
        Assert.Equal(address + "#record-notes", added.Headers.Location?.OriginalString);

        const string reason = "The claim numbers do not match; PCH asked to reissue the instruction";

        using var closed = await PostAsync(client, $"/Unidentified/{itemId:D}?handler=Close", new()
        {
            ["editLeaseToken"] = await EditTokenAsync(client, itemId),
            ["expectedVersion"] = (await VersionAsync(factory, itemId)).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["operationKey"] = Guid.NewGuid().ToString("N"),
            ["reason"] = reason
        });
        Assert.Equal(HttpStatusCode.Redirect, closed.StatusCode);

        var record = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");
        Assert.Contains("data-unidentified-state=\"closed\"", record, StringComparison.Ordinal);
        Assert.Contains("data-unidentified-action=\"reopen\"", record, StringComparison.Ordinal);
        Assert.Contains("href=\"/Cases?tab=unassigned&amp;show=closed\"", record, StringComparison.Ordinal);
        Assert.Contains(reason, WebUtility.HtmlDecode(record), StringComparison.Ordinal);
        Assert.DoesNotContain("data-unidentified-action=\"close\"", record, StringComparison.Ordinal);

        Assert.Contains("Awaiting the correct claim number.", record, StringComparison.Ordinal);
        Assert.DoesNotContain("data-record-note-form", record, StringComparison.Ordinal);
        using var refused = await PostAsync(client, address + "?handler=AddNote", new()
        {
            ["note"] = "Already closed.",
            ["operationKey"] = Guid.NewGuid().ToString("N")
        });
        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        Assert.DoesNotContain("Already closed.", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var open = await IntakeWebDriver.GetHtmlAsync(client, "/Cases?tab=unassigned&show=unidentified");
        Assert.DoesNotContain($">{reference}</a>", open, StringComparison.Ordinal);
        var closedList = await IntakeWebDriver.GetHtmlAsync(client, "/Cases?tab=unassigned&show=closed");
        Assert.Contains($">{reference}</a>", closedList, StringComparison.Ordinal);
        Assert.Contains($"Closed · {reason}", WebUtility.HtmlDecode(closedList), StringComparison.Ordinal);

        using var reopened = await PostAsync(client, $"/Unidentified/{itemId:D}?handler=Reopen", new()
        {
            ["expectedVersion"] = (await VersionAsync(factory, itemId)).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["operationKey"] = Guid.NewGuid().ToString("N"),
            ["reason"] = "PCH reissued the instruction under the same claim."
        });
        Assert.Equal(HttpStatusCode.Redirect, reopened.StatusCode);

        var active = await IntakeWebDriver.GetHtmlAsync(client, address);
        Assert.Contains("data-record-note-form", active, StringComparison.Ordinal);
        Assert.Contains("Awaiting the correct claim number.", active, StringComparison.Ordinal);
        Assert.DoesNotContain("Already closed.", active, StringComparison.Ordinal);
        var back = await IntakeWebDriver.GetHtmlAsync(client, "/Cases?tab=unassigned&show=unidentified");
        Assert.Contains($">{reference}</a>", back, StringComparison.Ordinal);
        // The reopen begins a new occurrence, so a Work Centre dismissal before it no longer hides the row.
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>();
        var reopenedAt = (await store.HistoryAsync(itemId, CancellationToken.None)).Max(entry => entry.OccurredAtUtc);
        var row = Assert.Single(await store.ListQueueAsync(null, CancellationToken.None), item => item.Id == itemId);
        Assert.Equal(reopenedAt, row.OpenedAtUtc);
    }

    [Fact]
    public async Task ACloseWithoutAReasonIsRefusedAndTheItemStaysOpen()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var (_, itemId, _) = await SeedOpenItemAsync(factory, UnidentifiedReasonCode.UnreadableOrCorruptContent);

        using var refused = await PostAsync(client, $"/Unidentified/{itemId:D}?handler=Close", new()
        {
            ["editLeaseToken"] = await EditTokenAsync(client, itemId),
            ["expectedVersion"] = (await VersionAsync(factory, itemId)).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["operationKey"] = Guid.NewGuid().ToString("N"),
            ["reason"] = " "
        });

        Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
        Assert.Equal($"/Unidentified/{itemId:D}", refused.Headers.Location?.OriginalString);
        var html = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");
        AssertRefusalShownWithDialogsClosed(html, "unidentified-close-dialog");
        await using var scope = factory.Services.CreateAsyncScope();
        var item = await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>().GetAsync(itemId, CancellationToken.None);
        Assert.Equal(UnidentifiedState.Open, item!.State);
    }

    [Fact]
    public async Task ARefusedLinkToCaseShowsTheAlertWithTheDialogClosedAndSearchStillOpensIt()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var (_, itemId, _) = await SeedOpenItemAsync(factory, UnidentifiedReasonCode.UnreadableOrCorruptContent);

        using var refused = await PostAsync(client, $"/Unidentified/{itemId:D}?handler=LinkCase", new()
        {
            ["editLeaseToken"] = await EditTokenAsync(client, itemId),
            ["caseId"] = Guid.NewGuid().ToString("D"),
            ["operationKey"] = Guid.NewGuid().ToString("N"),
            ["caseQuery"] = "AB12"
        });

        Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
        Assert.Equal($"/Unidentified/{itemId:D}", refused.Headers.Location?.OriginalString);
        var html = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");
        AssertRefusalShownWithDialogsClosed(
            html,
            "unidentified-link-dialog",
            "The material was not linked because the Case or the item changed, someone is editing the Case, or the link is not permitted.");

        // Searching cases inside the Link to Case dialogue still keeps that dialogue open.
        var searching = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}?dialog=link&caseQuery=AB12");
        Assert.Contains(
            "id=\"unidentified-link-dialog\" class=\"dialog-backdrop\" data-dialog=\"unidentified-link-dialog\" data-dialog-open-on-load=\"true\"",
            searching,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARefusedRegisterImagesShowsTheAlertWithTheDialogClosed()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var (itemId, _) = await UploadUnidentifiedImageAsync(factory, client);

        using var refused = await PostAsync(client, $"/Unidentified/{itemId:D}?handler=RegisterImages", new()
        {
            ["editLeaseToken"] = await EditTokenAsync(client, itemId),
            ["vehicleRegistration"] = " ",
            ["reason"] = "Checked the plate.",
            ["operationKey"] = Guid.NewGuid().ToString("N")
        });

        Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
        Assert.Equal($"/Unidentified/{itemId:D}", refused.Headers.Location?.OriginalString);
        var html = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");
        AssertRefusalShownWithDialogsClosed(html, "unidentified-register-dialog");
    }

    [Fact]
    public async Task ARefusedOpenTriageShowsTheAlertWithTheDialogClosed()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var acceptedMatch = new IntakeEvidence(
            IntakeEvidenceSource.SystemDefault,
            IntakeEvidenceStrength.Strong,
            IntakeEvidenceFinding.AcceptedTriageMatch,
            string.Empty,
            "Accepted Triage match held for want of a registration.",
            MatcherKey: "unidentified-triage-refusal-test",
            MatcherVersion: 1);
        var draft = new InstructionDraft(
            SuggestedPrincipalCode: "QDOS",
            ClaimantName: null,
            ClaimNumber: "TRIAGE-REFUSAL-1",
            VehicleRegistration: null,
            VehicleMake: null,
            VehicleModel: null,
            VehicleMileage: null,
            AccidentCircumstances: null,
            DateOfIncident: null,
            InspectionAddress: null);
        var (_, itemId, _) = await SeedOpenItemAsync(
            factory,
            UnidentifiedReasonCode.NoUsableIdentification,
            evidence: [acceptedMatch],
            draft: draft);

        using var refused = await PostAsync(client, $"/Unidentified/{itemId:D}?handler=OpenTriage", new()
        {
            ["editLeaseToken"] = await EditTokenAsync(client, itemId),
            ["vehicleRegistration"] = " ",
            ["operationKey"] = Guid.NewGuid().ToString("N")
        });

        Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
        Assert.Equal($"/Unidentified/{itemId:D}", refused.Headers.Location?.OriginalString);
        var html = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");
        AssertRefusalShownWithDialogsClosed(html, "unidentified-triage-dialog");
    }

    [Fact]
    public async Task ARefusedReopenShowsTheAlertWithTheDialogClosed()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var (_, itemId, _) = await SeedOpenItemAsync(factory, UnidentifiedReasonCode.UnreadableOrCorruptContent);
        await CloseAsync(factory, client, itemId);

        using var refused = await PostAsync(client, $"/Unidentified/{itemId:D}?handler=Reopen", new()
        {
            ["expectedVersion"] = (await VersionAsync(factory, itemId)).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["operationKey"] = Guid.NewGuid().ToString("N"),
            ["reason"] = " "
        });

        Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
        Assert.Equal($"/Unidentified/{itemId:D}", refused.Headers.Location?.OriginalString);
        var html = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");
        AssertRefusalShownWithDialogsClosed(html, "unidentified-reopen-dialog");
    }

    private static void AssertRefusalShownWithDialogsClosed(string html, string dialogId, string? expectedText = null)
    {
        Assert.Contains($"id=\"{dialogId}\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-dialog-open-on-load=\"true\"", html, StringComparison.Ordinal);
        var alert = Regex.Match(
            html,
            "<div class=\"notice notice--danger\" role=\"alert\">(.*?)</div>",
            RegexOptions.Singleline | RegexOptions.CultureInvariant);
        Assert.True(alert.Success, "Expected the refusal alert on the Unidentified page.");
        var text = WebUtility.HtmlDecode(Regex.Replace(alert.Groups[1].Value, "<[^>]+>", string.Empty)).Trim();
        Assert.False(string.IsNullOrWhiteSpace(text));
        if (expectedText is not null)
        {
            Assert.Contains(expectedText, text, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Operator, 12 October 2026: material that came in an e-mail offers Reply
    /// to that e-mail once the item is closed, when a mailbox can send.
    /// While it is open, Request again is that same reply, so Reply is not
    /// offered beside it.
    /// </summary>
    [Fact]
    public async Task AClosedItemFromAnEmailOffersReplyWhereAnOpenOneOffersRequestAgain()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var messageId = await SeedSourceMessageAsync(factory, sendReady: true);
        var (_, itemId, _) = await SeedOpenItemAsync(
            factory, UnidentifiedReasonCode.UnreadableOrCorruptContent, sourceMessageId: messageId);

        var open = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");
        Assert.Contains(
            $"href=\"/Inbox/{messageId:D}?compose=reply&amp;returnItem={itemId:D}&amp;returnSection=files\" data-unidentified-action=\"request-again\"",
            open,
            StringComparison.Ordinal);
        Assert.DoesNotContain("data-unidentified-action=\"reply\"", open, StringComparison.Ordinal);

        await CloseAsync(factory, client, itemId);

        var record = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");
        Assert.Contains("data-unidentified-state=\"closed\"", record, StringComparison.Ordinal);
        Assert.Contains(
            $"href=\"/Inbox/{messageId:D}?compose=reply&amp;returnItem={itemId:D}&amp;returnSection=files\" data-unidentified-action=\"reply\"",
            record,
            StringComparison.Ordinal);
        Assert.DoesNotContain("data-unidentified-action=\"request-again\"", record, StringComparison.Ordinal);
    }

    /// <summary>A closed item offers no Reply while no mailbox can send, the one its e-mail arrived in included.</summary>
    [Fact]
    public async Task AClosedItemOffersNoReplyWhileNoMailboxCanSend()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var messageId = await SeedSourceMessageAsync(factory, sendReady: false);
        var (_, itemId, _) = await SeedOpenItemAsync(
            factory, UnidentifiedReasonCode.UnreadableOrCorruptContent, sourceMessageId: messageId);

        await CloseAsync(factory, client, itemId);

        var record = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");
        Assert.Contains("data-unidentified-state=\"closed\"", record, StringComparison.Ordinal);
        Assert.Contains($"href=\"/Inbox?open={messageId:D}\" data-unidentified-action=\"open-message\"", record, StringComparison.Ordinal);
        Assert.DoesNotContain("data-unidentified-action=\"reply\"", record, StringComparison.Ordinal);
        Assert.DoesNotContain("compose=reply", record, StringComparison.Ordinal);
    }

    /// <summary>A stored original that opens through Open message never reads "Original file unavailable".</summary>
    [Fact]
    public async Task AStoredEmailSourceDoesNotReadUnavailable()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var messageId = await SeedSourceMessageAsync(factory, sendReady: false);
        IntakeAssetRecord[] stored =
        [
            new(
                Guid.NewGuid(), "uploaded source", "unreadable-document.pdf", "application/pdf",
                IntakeAssetKind.Source, IntakeAssetDisposition.Source, 2048,
                "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
                "test-source-key", null, null, null, null, IncomingArtifactCustodyState.Confirmed)
        ];
        var (_, itemId, _) = await SeedOpenItemAsync(
            factory, UnidentifiedReasonCode.UnreadableOrCorruptContent, stored, sourceMessageId: messageId);

        var record = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");

        Assert.Contains("data-unidentified-action=\"open-message\"", record, StringComparison.Ordinal);
        Assert.DoesNotContain("data-unidentified-source-unavailable", record, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACouldNotBeReadItemSaysSo()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var (_, itemId, _) = await SeedOpenItemAsync(factory, UnidentifiedReasonCode.CouldNotBeRead);

        var html = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");

        Assert.Contains("data-unidentified-unreadable", html, StringComparison.Ordinal);
        Assert.Contains("Could not be read", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task APdfWithSelectedPhotographsShowsOnlyThosePhotographsAndTheirCustodyState()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        const string sourceHash = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        var source = new IntakeAssetRecord(
            Guid.NewGuid(), "uploaded source", "vehicle-images.pdf", "application/pdf",
            IntakeAssetKind.Source, IntakeAssetDisposition.Source, 2048, sourceHash,
            "test-source-key", null, null, null, null);
        var firstPhoto = new IntakeAssetRecord(
            Guid.NewGuid(), "vehicle-images.pdf, page 1, image 2", "damage-one.jpg", "image/jpeg",
            IntakeAssetKind.EmbeddedImage, IntakeAssetDisposition.Embedded, 121_652,
            "CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC", "test-photo-one-key",
            1, null, 547, 650, IncomingArtifactCustodyState.Confirmed);
        var secondPhoto = new IntakeAssetRecord(
            Guid.NewGuid(), "vehicle-images.pdf, page 1, image 3", "damage-two.jpg", "image/jpeg",
            IntakeAssetKind.EmbeddedImage, IntakeAssetDisposition.Embedded, 125_101,
            "DDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDD", "test-photo-two-key",
            1, null, 552, 650, IncomingArtifactCustodyState.Confirmed);
        var (receiptId, itemId, _) = await SeedOpenItemAsync(
            factory,
            UnidentifiedReasonCode.NoUsableIdentification,
            [source, firstPhoto, secondPhoto]);

        var html = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");

        Assert.Contains("2 photographs extracted from the retained file.", html, StringComparison.Ordinal);
        Assert.Contains($"/Received/{receiptId:D}/Asset/{firstPhoto.Id:D}", html, StringComparison.Ordinal);
        Assert.Contains($"/Received/{receiptId:D}/Asset/{secondPhoto.Id:D}", html, StringComparison.Ordinal);
        Assert.Contains("Storage status unknown", html, StringComparison.Ordinal);
        Assert.Contains("Original file", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AGroupOfProcessedPdfReceiptsShowsEachOriginalAndSelectedPhotograph()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var (itemId, first, second) = await SeedGroupedPdfItemAsync(factory);

        var html = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");

        Assert.Contains(first.Source.FileName, html, StringComparison.Ordinal);
        Assert.Contains(second.Source.FileName, html, StringComparison.Ordinal);
        Assert.Contains($"/Received/{first.ReceiptId:D}/Asset/{first.Photo.Id:D}", html, StringComparison.Ordinal);
        Assert.Contains($"/Received/{second.ReceiptId:D}/Asset/{second.Photo.Id:D}", html, StringComparison.Ordinal);
        Assert.Contains("2 photographs extracted from the retained files.", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AGroupItemInterleavesMemberReadingsInHistoryNewestFirst()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var (itemId, _, _, readingIdsInMemberOrder) = await SeedGroupedReadingsAsync(factory);

        var html = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");

        // Readings at three, two and one minutes after the item opened.
        Assert.DoesNotContain("unidentified-readings-title", html, StringComparison.Ordinal);
        Assert.Contains("data-case-history=\"history\"", html, StringComparison.Ordinal);
        var positions = new[] { readingIdsInMemberOrder[1], readingIdsInMemberOrder[0], readingIdsInMemberOrder[2] }
            .Select(readingId => html.IndexOf($"data-reading=\"{readingId:D}\"", StringComparison.Ordinal))
            .ToArray();
        Assert.All(positions, position => Assert.True(position >= 0));
        Assert.Equal(positions.Order(), positions);
    }

    [Fact]
    public async Task AGroupItemPageReadsItsMemberReceiptsOnce()
    {
        var counter = new SqlStatementCounter();
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, useIntegrationTestAuthentication: false, commandInterceptor: counter);
        using var client = IntakeWebDriver.CreateClient(factory);
        var (itemId, first, second) = await SeedGroupedPdfItemAsync(factory);

        counter.Reset();
        var html = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");

        Assert.Contains(first.Source.FileName, html, StringComparison.Ordinal);
        Assert.Contains(second.Source.FileName, html, StringComparison.Ordinal);
        // A whole-receipt read is a receipt statement and an Assets statement:
        // count the receipt statements. The context reads the members once and
        // the page draws from that read.
        Assert.Equal(
            1,
            counter.CountContaining(
                "[IntakeReceipts]",
                "[InstructionDrafts]",
                "[IntakeMailRouteDecisions]",
                "[IntakeManualAssociations]")
            - counter.CountContaining(
                "[IntakeReceipts]",
                "[IntakeAssets]",
                "[InstructionDrafts]",
                "[IntakeMailRouteDecisions]",
                "[IntakeManualAssociations]"));
        // The members' readings are one set read, which the page draws from.
        Assert.Equal(1, counter.CountContaining("[ImageVrmSuggestions]"));
    }

    /// <summary>
    /// An Unidentified group that came from a WhatsApp chat shows its Image
    /// Source and suggested Principal, read from the chat's messages: a chat
    /// confirmed to a Claim Source lists the Principals the contact is linked
    /// to, and nothing is recorded.
    /// </summary>
    [Fact]
    public async Task AWhatsAppGroupItemShowsItsImageSourceAndSuggestedPrincipal()
    {
        const string chatJid = "447700900124@s.whatsapp.net";
        var at = new DateTimeOffset(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
        using var baseFactory = new IntakeWebApplicationFactory("Development", true, useIntegrationTestAuthentication: false);
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.UseSetting("WhatsApp:Readers:office1:Token", "test-unidentified-image-source-token"));
        using var client = IntakeWebDriver.CreateClient(factory);
        var (itemId, first, second) = await SeedGroupedPdfItemAsync(baseFactory);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var item = await services.GetRequiredService<IUnidentifiedStore>().GetAsync(itemId, CancellationToken.None);
        Assert.NotNull(item);
        var dbFactory = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await services.GetRequiredService<IWhatsAppStore>().ApplyBatchAsync("default",
            new(
                Guid.NewGuid(), false, at,
                new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 1, 0, 0, 0, null, false, at, 1),
                null,
                [new WhatsAppChatInput(chatJid, "Hallam chat", false, null, null, null, null, null, false, at, 0, 0, null, false, false)],
                null,
                [Message("m-member-1", chatJid, at, "Pat"), Message("m-member-2", chatJid, at, "Pat")],
                null, null, null),
            WhatsAppOwnNumbers.None,
            at,
            CancellationToken.None);
        await using (var context = await dbFactory.CreateDbContextAsync())
        {
            // The burst's member tokens as production names them, from the first
            // message's id; the group came from a chat, and its members carry them.
            var firstMessageId = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(message => message.ProviderMessageId == "m-member-1")
                .Select(message => message.Id)
                .SingleAsync();
            var firstToken = WhatsAppBurstIntake.GroupToken(firstMessageId);
            var secondToken = WhatsAppBurstIntake.MemberToken(firstMessageId, 1);
            await context.Database.ExecuteSqlAsync(
                $"UPDATE RetainedWhatsAppMessages SET MediaBurstKey = {firstToken} WHERE ProviderMessageId = 'm-member-1'");
            await context.Database.ExecuteSqlAsync(
                $"UPDATE RetainedWhatsAppMessages SET MediaBurstKey = {secondToken} WHERE ProviderMessageId = 'm-member-2'");
            await context.Database.ExecuteSqlAsync(
                $"UPDATE IntakeSubmissionGroups SET SourceChannel = N'whatsapp' WHERE Id = {item.Origin.Id}");
            await context.Database.ExecuteSqlAsync(
                $"UPDATE IntakeReceipts SET SourceChannel = N'whatsapp', ExternalReceiptToken = {firstToken} WHERE Id = {first.ReceiptId}");
            await context.Database.ExecuteSqlAsync(
                $"UPDATE IntakeReceipts SET SourceChannel = N'whatsapp', ExternalReceiptToken = {secondToken} WHERE Id = {second.ReceiptId}");
            var chat = await context.Set<WhatsAppChatEntity>().AsNoTracking().SingleAsync(row => row.ChatJid == chatJid);
            var qdos = await SeededPrincipals.QdosAsync(context);
            var insurer = new OrganizationEntity { Id = Guid.NewGuid(), Role = "claim_source", Name = "Hallam Claims", Active = true, Version = 0 };
            context.Add(insurer);
            context.Add(new ContactPrincipalLinkEntity { PrincipalId = qdos.Id, OrganizationId = insurer.Id });
            context.Add(new WhatsAppChatContactLinkEntity
            {
                Id = Guid.NewGuid(), ChatId = chat.Id, OrganizationId = insurer.Id,
                State = WhatsAppLinkStates.Confirmed, EvidenceKind = WhatsAppLinkEvidence.Staff,
                CreatedAtUtc = at, OperationKey = "unidentified-image-source-" + itemId.ToString("N"), Version = 1
            });
            await context.SaveChangesAsync();
        }

        var html = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");
        Assert.Contains("Image Source", html, StringComparison.Ordinal);
        Assert.Contains("data-unidentified-image-source=\"contact\"", html, StringComparison.Ordinal);
        Assert.Contains("Hallam Claims", html, StringComparison.Ordinal);
        Assert.Contains("Claim Source", html, StringComparison.Ordinal);
        Assert.Contains("data-unidentified-suggested-principal=\"QDOS\"", html, StringComparison.Ordinal);
        Assert.Contains("Hallam chat · Pat", html, StringComparison.Ordinal);

        await using var read = await (await baseFactory.DatabaseAsync).CreateContextAsync();
        await read.Set<RetainedWhatsAppMessageEntity>()
            .Where(message => message.ProviderMessageId == "m-member-1" || message.ProviderMessageId == "m-member-2")
            .ExecuteUpdateAsync(update => update.SetProperty(message => message.RevokedAtUtc, at.AddMinutes(1)));
        var unavailable = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");
        Assert.Contains("WhatsApp messages could not be loaded.", unavailable, StringComparison.Ordinal);
        Assert.DoesNotContain("Correspondence · 0", unavailable, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AWhatsAppGroupItemShowsChatRegistrationsAndPrefillsRegisterImagesPlateFirst()
    {
        const string chatJid = "447700900129@s.whatsapp.net";
        var firstAt = new DateTimeOffset(2031, 5, 6, 10, 0, 0, TimeSpan.Zero);
        var secondAt = firstAt.AddSeconds(25);
        using var baseFactory = new IntakeWebApplicationFactory("Development", true, useIntegrationTestAuthentication: false);
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.UseSetting("WhatsApp:Readers:office1:Token", "test-unidentified-chat-reg-token"));
        using var client = IntakeWebDriver.CreateClient(factory);
        var (itemId, first, second) = await SeedGroupedPdfItemAsync(baseFactory);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var item = await services.GetRequiredService<IUnidentifiedStore>().GetAsync(itemId, CancellationToken.None);
        Assert.NotNull(item);
        var dbFactory = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await services.GetRequiredService<IWhatsAppStore>().ApplyBatchAsync("default",
            new(
                Guid.NewGuid(), false, secondAt.AddMinutes(16),
                new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 4, 0, 0, 0, null, false, secondAt.AddMinutes(16), 1),
                null,
                [new WhatsAppChatInput(chatJid, "Yard chat", false, null, null, null, null, null, false, secondAt.AddMinutes(16), 0, 0, null, false, false)],
                null,
                [
                    Message("chat-member-1", chatJid, firstAt, "Pat"),
                    Message("chat-member-2", chatJid, secondAt, "Pat"),
                    Message("chat-reg-in", chatJid, firstAt.AddMinutes(15).AddSeconds(10), "Pat") with { Body = "Photos are for AB12 CDE" },
                    Message("chat-reg-out", chatJid, secondAt.AddMinutes(15).AddSeconds(1), "Pat") with { Body = "Different job ZZ99 ZZZ" }
                ],
                null, null, null),
            WhatsAppOwnNumbers.None,
            secondAt.AddMinutes(16),
            CancellationToken.None);
        string firstToken;
        string secondToken;
        await using (var context = await dbFactory.CreateDbContextAsync())
        {
            var firstMessageId = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(message => message.ProviderMessageId == "chat-member-1")
                .Select(message => message.Id)
                .SingleAsync();
            firstToken = WhatsAppBurstIntake.GroupToken(firstMessageId);
            secondToken = WhatsAppBurstIntake.MemberToken(firstMessageId, 1);
            await context.Database.ExecuteSqlAsync(
                $"UPDATE IntakeSubmissionGroups SET SourceChannel = N'whatsapp' WHERE Id = {item.Origin.Id}");
            await context.Database.ExecuteSqlAsync(
                $"UPDATE IntakeReceipts SET SourceChannel = N'whatsapp', ExternalReceiptToken = {firstToken}, ReceivedAtUtc = {firstAt} WHERE Id = {first.ReceiptId}");
            await context.Database.ExecuteSqlAsync(
                $"UPDATE IntakeReceipts SET SourceChannel = N'whatsapp', ExternalReceiptToken = {secondToken}, ReceivedAtUtc = {secondAt} WHERE Id = {second.ReceiptId}");
        }

        // 0. Zero marks, no plate reading -> window still measured from the last received image (10:00:25 -> includes 10:15:10, excludes 10:15:26).
        // The registration is prefilled in Register images, which the page offers while it is being edited.
        var (_, zeroMarksHtml) = await RecordEditTestDriver.PressEditAsync(client, $"/Unidentified/{itemId:D}");
        Assert.Contains("data-unidentified-state=\"open\"", zeroMarksHtml, StringComparison.Ordinal);
        Assert.Contains("data-unidentified-chat-registrations=\"AB12CDE\"", zeroMarksHtml, StringComparison.Ordinal);
        Assert.Contains("data-unidentified-chat-messages>", zeroMarksHtml, StringComparison.Ordinal);
        var feed = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}?handler=WhatsAppTab");
        Assert.Contains("Photos are for AB12 CDE", feed, StringComparison.Ordinal);
        Assert.DoesNotContain("ZZ99 ZZZ", feed, StringComparison.Ordinal);
        Assert.DoesNotContain("data-case-wa-unlink", feed, StringComparison.Ordinal);
        Assert.Contains("Photos are for AB12 CDE", zeroMarksHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("ZZ99 ZZZ", zeroMarksHtml, StringComparison.Ordinal);
        Assert.Contains(
            "id=\"unidentified-register-vrm\" class=\"mono\" name=\"vehicleRegistration\" value=\"AB12CDE\"",
            zeroMarksHtml,
            StringComparison.Ordinal);

        // 1. Partial mark (first message marked, second unmarked) -> still includes 10:15:10 and prefills AB12CDE.
        await using (var context = await dbFactory.CreateDbContextAsync())
        {
            await context.Database.ExecuteSqlAsync(
                $"UPDATE RetainedWhatsAppMessages SET MediaBurstKey = {firstToken} WHERE ProviderMessageId = 'chat-member-1'");
        }

        var partialMarksHtml = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");
        Assert.Contains("data-unidentified-chat-registrations=\"AB12CDE\"", partialMarksHtml, StringComparison.Ordinal);
        Assert.Contains("Photos are for AB12 CDE", partialMarksHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("ZZ99 ZZZ", partialMarksHtml, StringComparison.Ordinal);
        Assert.Contains(
            "id=\"unidentified-register-vrm\" class=\"mono\" name=\"vehicleRegistration\" value=\"AB12CDE\"",
            partialMarksHtml,
            StringComparison.Ordinal);

        await using (var context = await dbFactory.CreateDbContextAsync())
        {
            await context.Database.ExecuteSqlAsync(
                $"UPDATE RetainedWhatsAppMessages SET MediaBurstKey = {secondToken} WHERE ProviderMessageId = 'chat-member-2'");
        }

        // 2. One pending plate reading -> plate wins (plate first), while chat registration remains visible.
        await RecordReadingAsync(baseFactory, first, "XY34ZZZ", secondAt.AddMinutes(2));
        var onePlateHtml = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");
        Assert.Contains("data-unidentified-chat-registrations=\"AB12CDE\"", onePlateHtml, StringComparison.Ordinal);
        Assert.Contains(
            "id=\"unidentified-register-vrm\" class=\"mono\" name=\"vehicleRegistration\" value=\"XY34ZZZ\"",
            onePlateHtml,
            StringComparison.Ordinal);

        // 3. Conflicting second pending plate reading -> prefill stays blank (never falls back to chat AB12CDE).
        await RecordReadingAsync(baseFactory, second, "MN78PQR", secondAt.AddMinutes(3));
        var conflictingHtml = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");
        Assert.Contains("data-unidentified-chat-registrations=\"AB12CDE\"", conflictingHtml, StringComparison.Ordinal);
        var conflictingInput = Regex.Match(
            conflictingHtml,
            "<input[^>]*id=\"unidentified-register-vrm\"[^>]*>",
            RegexOptions.CultureInvariant);
        Assert.True(conflictingInput.Success);
        Assert.DoesNotContain("value=\"", conflictingInput.Value, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AWhatsAppGroupPageCostsTheSameForSixImagesAsForThree()
    {
        const string chatJid = "447700900130@s.whatsapp.net";
        var at = new DateTimeOffset(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
        var counter = new SqlStatementCounter();
        using var baseFactory = new IntakeWebApplicationFactory(
            "Development", true, useIntegrationTestAuthentication: false, commandInterceptor: counter);
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.UseSetting("WhatsApp:Readers:office1:Token", "test-unidentified-wa-budget-token"));
        using var client = IntakeWebDriver.CreateClient(factory);

        var threeId = await SeedWhatsAppGroupAsync(baseFactory, factory, chatJid, 3, at, "wa3");
        var sixId = await SeedWhatsAppGroupAsync(baseFactory, factory, chatJid, 6, at.AddHours(1), "wa6");
        // Warm one-off reference reads before measuring.
        _ = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{threeId:D}");

        counter.Reset();
        var threeHtml = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{threeId:D}");
        var threeMessageReads = counter.CountMentioning("[RetainedWhatsAppMessages]");
        var threeContactReads = counter.CountMentioning("[WhatsAppChatContactLinks]");
        var threeTotal = counter.Count;
        var threeDesc = counter.Describe();

        counter.Reset();
        var sixHtml = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{sixId:D}");
        var sixMessageReads = counter.CountMentioning("[RetainedWhatsAppMessages]");
        var sixContactReads = counter.CountMentioning("[WhatsAppChatContactLinks]");
        var sixTotal = counter.Count;
        var sixDesc = counter.Describe();

        Assert.Contains("data-unidentified-chat-registrations=\"AB12CDE\"", threeHtml, StringComparison.Ordinal);
        Assert.Contains("data-unidentified-chat-registrations=\"AB12CDE\"", sixHtml, StringComparison.Ordinal);
        Assert.Contains("data-unidentified-chat-messages", threeHtml, StringComparison.Ordinal);
        Assert.Contains("data-unidentified-chat-messages", sixHtml, StringComparison.Ordinal);
        Assert.True(
            threeMessageReads == sixMessageReads && threeContactReads == sixContactReads && threeTotal == sixTotal,
            $"WhatsApp Unidentified group page grew from 3 to 6 images: {threeTotal} ({threeMessageReads} msg / {threeContactReads} link) vs {sixTotal} ({sixMessageReads} msg / {sixContactReads} link)."
            + Environment.NewLine + threeDesc
            + Environment.NewLine + "---" + Environment.NewLine + sixDesc);
    }

    [Fact]
    public async Task TheChatUsesTheCaseCursorEvenWhenSeveralMessagesShareATime()
    {
        const string chatJid = "447700900131@s.whatsapp.net";
        var at = new DateTimeOffset(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
        using var baseFactory = new IntakeWebApplicationFactory("Development", true, useIntegrationTestAuthentication: false);
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.UseSetting("WhatsApp:Readers:office1:Token", "test-unidentified-wa-cursor-token"));
        using var client = IntakeWebDriver.CreateClient(factory);
        const int take = Pegasus.Web.Pages.Cases.DetailsModel.DefaultCaseWhatsAppTake;
        var id = await SeedWhatsAppGroupAsync(baseFactory, factory, chatJid, 3, at, "cursor", nearby: take);
        var address = $"/Unidentified/{id:D}";
        var record = await IntakeWebDriver.GetHtmlAsync(client, address);
        Assert.Contains($"Correspondence · {take + 4}", WebUtility.HtmlDecode(record), StringComparison.Ordinal);
        Assert.DoesNotContain("data-case-wa-msg=", record, StringComparison.Ordinal);

        var newest = await IntakeWebDriver.GetHtmlAsync(client, address + "?handler=WhatsAppTab");
        var earlierLink = Regex.Match(newest, "href=\"([^\"]*beforeUtc=[^\"]+)\"");
        Assert.True(earlierLink.Success);
        var earlier = await IntakeWebDriver.GetHtmlAsync(client, WebUtility.HtmlDecode(earlierLink.Groups[1].Value));
        Assert.Contains("Newest messages", earlier, StringComparison.Ordinal);
        Assert.DoesNotContain("beforeUtc=", earlier, StringComparison.Ordinal);
        static string[] Ids(string html) =>
            Regex.Matches(html, "data-case-wa-msg=\"([^\"]+)\"").Select(match => match.Groups[1].Value).ToArray();
        Assert.Equal(take, Ids(newest).Length);
        Assert.Equal(4, Ids(earlier).Length);
        Assert.Empty(Ids(newest).Intersect(Ids(earlier)));
    }

    private static async Task<Guid> SeedWhatsAppGroupAsync(
        IntakeWebApplicationFactory baseFactory,
        WebApplicationFactory<Program> factory,
        string chatJid,
        int memberCount,
        DateTimeOffset at,
        string prefix,
        int nearby = 0)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var messages = new List<WhatsAppMessageInput>();
        var providerIds = new List<string>();
        for (var ordinal = 0; ordinal < memberCount; ordinal++)
        {
            var providerId = $"{prefix}-m{ordinal}-{Guid.NewGuid():N}";
            providerIds.Add(providerId);
            messages.Add(Message(providerId, chatJid, at.AddSeconds(ordinal), "Pat"));
        }

        for (var index = 0; index < nearby; index++)
        {
            messages.Add(Message($"{prefix}-nearby-{index}", chatJid, at.AddMinutes(1), "Pat")
                with { Body = $"Message {index}" });
        }
        messages.Add(Message($"{prefix}-reg", chatJid, at.AddMinutes(5), "Pat") with { Body = "Vehicle is AB12 CDE" });
        await services.GetRequiredService<IWhatsAppStore>().ApplyBatchAsync("default",
            new(
                Guid.NewGuid(), false, at.AddMinutes(5),
                new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, messages.Count, 0, 0, 0, null, false, at.AddMinutes(5), 1),
                null,
                [new WhatsAppChatInput(chatJid, "Yard chat", false, null, null, null, null, null, false, at.AddMinutes(5), 0, 0, null, false, false)],
                null,
                messages,
                null, null, null),
            WhatsAppOwnNumbers.None,
            at.AddMinutes(5),
            CancellationToken.None);

        Guid firstMessageId;
        await using (var context = await (await baseFactory.DatabaseAsync).CreateContextAsync())
        {
            firstMessageId = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(message => message.ProviderMessageId == providerIds[0])
                .Select(message => message.Id)
                .SingleAsync();
        }

        var groupId = Guid.NewGuid();
        var groupToken = WhatsAppBurstIntake.GroupToken(firstMessageId);
        var groupStore = services.GetRequiredService<IIntakeSubmissionGroupStore>();
        await groupStore.GetOrCreateAsync(
            groupId,
            IntakeSourceChannel.WhatsApp,
            groupToken,
            memberCount,
            "test-actor",
            at,
            null,
            null,
            CancellationToken.None);
        var workStore = services.GetRequiredService<IIntakeWorkStore>();
        var receiptStore = services.GetRequiredService<IIntakeReceiptStore>();
        for (var ordinal = 0; ordinal < memberCount; ordinal++)
        {
            var token = WhatsAppBurstIntake.MemberToken(firstMessageId, ordinal);
            var memberAt = at.AddSeconds(ordinal);
            var hash = new string((char)('1' + ordinal), 64);
            var photo = new IntakeAssetRecord(
                Guid.NewGuid(), $"photo {ordinal + 1}", $"wa-{ordinal + 1}.jpg", "image/jpeg",
                IntakeAssetKind.Source, IntakeAssetDisposition.Source, 1024, hash,
                $"{prefix}-photo-{ordinal}", null, null, 600, 400, IncomingArtifactCustodyState.Confirmed);
            var sourceIdentity = new IntakeSourceIdentity(IntakeSourceChannel.WhatsApp, token);
            var receipt = await receiptStore.StoreAsync(
                new IntakeReceiptDraft(
                    $"wa-{ordinal + 1}.jpg", "image/jpeg", 1024, hash, sourceIdentity, memberAt, memberAt,
                    "test-actor", IntakeDecision.NeedsSorting, "No readable registration", [], [], null, [], null, null,
                    "test-reader", "1", null, null, Assets: [photo]),
                CancellationToken.None);
            await using (var context = await (await baseFactory.DatabaseAsync).CreateContextAsync())
            {
                await context.IntakeAssets
                    .Where(asset => asset.Id == photo.Id)
                    .ExecuteUpdateAsync(update => update.SetProperty(asset => asset.CustodyStatus, "confirmed"));
                await context.Database.ExecuteSqlAsync(
                    $"UPDATE RetainedWhatsAppMessages SET MediaBurstKey = {token} WHERE ProviderMessageId = {providerIds[ordinal]}");
            }
            var staged = new IntakeStagedReceipt(
                Guid.NewGuid(), $"wa-{ordinal + 1}.jpg", "image/jpeg", 1024, hash,
                sourceIdentity, memberAt, "test-actor", $"{prefix}-staged-{ordinal}", memberAt);
            var received = await workStore.ReceiveAsync(staged, $"{prefix}-work:{ordinal}:{Guid.NewGuid():N}", CancellationToken.None);
            await groupStore.AddMemberAsync(groupId, ordinal, received, CancellationToken.None);
            var dispatch = Assert.IsType<IntakeWorkItem>(await workStore.ClaimDispatchAsync(staged.Id, memberAt, TimeSpan.FromMinutes(1), CancellationToken.None));
            await workStore.MarkDispatchedAsync(dispatch.Id, dispatch.LeaseToken!, memberAt, CancellationToken.None);
            var claimed = await workStore.ClaimProcessingAsync(staged.Id, memberAt, TimeSpan.FromMinutes(1), CancellationToken.None)
                ?? throw new InvalidOperationException("The test work item was not claimable.");
            await workStore.RecordEvaluationAsync(claimed.WorkItem.Id, claimed.WorkItem.LeaseToken!, receipt.Id, memberAt, false, CancellationToken.None);
            await workStore.CompleteProcessingAsync(claimed.WorkItem.Id, claimed.WorkItem.LeaseToken!, memberAt, CancellationToken.None);
        }

        var registered = await services.GetRequiredService<IRegisterUnidentified>().ExecuteAsync(
            new(
                UnidentifiedOrigin.SubmissionGroup(groupId),
                UnidentifiedReasonCode.NoUsableIdentification,
                "No readable registration was found in the photographs.",
                ActionActor.SystemWorker("test-worker"),
                $"{prefix}-register:{groupId:N}",
                at),
            CancellationToken.None);
        return registered.Item.Id;
    }

    private static WhatsAppMessageInput Message(string id, string chatJid, DateTimeOffset at, string sender) =>
        new(
            id, null, chatJid, false, null, sender, null, at, "chat", null, null, false, "photos of the car", null, null,
            null, null, null, false, null, null, null, null, null, null, null, null, null);

    [Fact]
    public async Task ListingSeveralReceiptsReadsTheirSuggestionsInOneCommand()
    {
        var counter = new SqlStatementCounter();
        using var factory = new IntakeWebApplicationFactory(
            "Development", true, useIntegrationTestAuthentication: false, commandInterceptor: counter);
        var (_, firstReceiptId, secondReceiptId, _) = await SeedGroupedReadingsAsync(factory);
        var unknownReceiptId = Guid.NewGuid();
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IVrmSuggestionStore>();

        counter.Reset();
        var byReceipt = await store.ListForReceiptsAsync(
            [firstReceiptId, secondReceiptId, unknownReceiptId, firstReceiptId],
            CancellationToken.None);
        Assert.True(
            counter.CountMentioning("[ImageVrmSuggestions]") == 1,
            "The suggestions were not read in exactly one command." + Environment.NewLine + counter.Describe());

        Assert.Equal(3, byReceipt.Count);
        Assert.Empty(byReceipt[unknownReceiptId]);
        foreach (var receiptId in new[] { firstReceiptId, secondReceiptId, unknownReceiptId })
        {
            Assert.Equal(await store.ListForReceiptAsync(receiptId, CancellationToken.None), byReceipt[receiptId]);
        }
        Assert.Equal(2, byReceipt[firstReceiptId].Count);
        Assert.Single(byReceipt[secondReceiptId]);

        counter.Reset();
        Assert.Empty(await store.ListForReceiptsAsync([], CancellationToken.None));
        Assert.True(
            counter.CountMentioning("[ImageVrmSuggestions]") == 0,
            "An empty request sent a command." + Environment.NewLine + counter.Describe());
    }

    [Fact]
    public async Task SendToAiQueuesOneUnidentifiedResolutionJobForTheItem()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var (_, itemId, reference) = await SeedOpenItemAsync(factory, UnidentifiedReasonCode.NoUsableIdentification);

        var html = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");
        Assert.Contains("data-unidentified-action=\"send-to-ai\"", html, StringComparison.Ordinal);
        Assert.Contains("Send Unidentified to AI", html, StringComparison.Ordinal);

        using var sent = await PostAsync(client, $"/Unidentified/{itemId:D}?handler=SendToAi", new()
        {
            ["operationKey"] = Guid.NewGuid().ToString("N")
        });

        Assert.Equal(HttpStatusCode.Redirect, sent.StatusCode);
        Assert.Equal($"/Unidentified/{itemId:D}", sent.Headers.Location?.OriginalString);
        await using var scope = factory.Services.CreateAsyncScope();
        var job = Assert.Single(await scope.ServiceProvider
            .GetRequiredService<IAiJobQueries>()
            .ListOpenAsync(CancellationToken.None));
        // The job's input is the U reference alone, started by staff.
        Assert.Equal(AiJobKind.UnidentifiedResolution, job.Kind);
        Assert.Equal(itemId, job.SubjectId);
        Assert.Equal(reference, job.SubjectReference);
        Assert.Equal(ActorKind.Staff, job.CreatedByKind);
        Assert.False(string.IsNullOrWhiteSpace(job.Instruction));

        var after = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");
        Assert.Contains("The Unidentified item was sent to AI.", after, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SendToAiSurfacesTheAdministratorSwitchAndCreatesNoJob()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var (_, itemId, _) = await SeedOpenItemAsync(factory, UnidentifiedReasonCode.NoUsableIdentification);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<ISendToAiControl>().SetEnabledAsync(
                false,
                ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]),
                "Paused for the test.",
                Guid.NewGuid().ToString("N"),
                CancellationToken.None);
        }

        using var refused = await PostAsync(client, $"/Unidentified/{itemId:D}?handler=SendToAi", new()
        {
            ["operationKey"] = Guid.NewGuid().ToString("N")
        });

        Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
        var after = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");
        Assert.Contains("AI work is not accepting new jobs.", after, StringComparison.Ordinal);
        await using var verify = factory.Services.CreateAsyncScope();
        Assert.Empty(await verify.ServiceProvider
            .GetRequiredService<IAiJobQueries>()
            .ListOpenAsync(CancellationToken.None));
    }

    [Fact]
    public async Task AClosedItemOffersNoSendToAiAndRefusesIt()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var (_, itemId, _) = await SeedOpenItemAsync(factory, UnidentifiedReasonCode.NoUsableIdentification);
        using var closed = await PostAsync(client, $"/Unidentified/{itemId:D}?handler=Close", new()
        {
            ["editLeaseToken"] = await EditTokenAsync(client, itemId),
            ["expectedVersion"] = (await VersionAsync(factory, itemId)).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["operationKey"] = Guid.NewGuid().ToString("N"),
            ["reason"] = "Not one of ours."
        });
        Assert.Equal(HttpStatusCode.Redirect, closed.StatusCode);

        var html = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");
        Assert.DoesNotContain("data-unidentified-action=\"send-to-ai\"", html, StringComparison.Ordinal);

        using var refused = await PostAsync(client, $"/Unidentified/{itemId:D}?handler=SendToAi", new()
        {
            ["operationKey"] = Guid.NewGuid().ToString("N")
        });

        Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
        await using var scope = factory.Services.CreateAsyncScope();
        Assert.Empty(await scope.ServiceProvider
            .GetRequiredService<IAiJobQueries>()
            .ListOpenAsync(CancellationToken.None));
    }

    /// <summary>
    /// Dismiss is offered only on a pending, suggested reading of an open item
    /// with a file of its own, and its handler follows that same rule.
    /// </summary>
    [Fact]
    public async Task DismissOnAPendingSuggestedReadingDismissesIt()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine("AB12CDE", confidence: 0.5));
        using var client = IntakeWebDriver.CreateClient(factory);
        var (itemId, reading) = await UploadUnidentifiedImageAsync(factory, client);
        Assert.Equal(VrmRecognitionOutcomeKind.Suggested, reading.Outcome);

        Assert.DoesNotContain(
            $"id=\"dismiss-reason-{reading.Id:D}\"",
            await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}"),
            StringComparison.Ordinal);
        var (_, html) = await RecordEditTestDriver.PressEditAsync(client, $"/Unidentified/{itemId:D}");
        Assert.Contains($"id=\"dismiss-reason-{reading.Id:D}\"", html, StringComparison.Ordinal);

        using var dismissed = await PostAsync(client, $"/Unidentified/{itemId:D}?handler=DismissReading", new()
        {
            ["editLeaseToken"] = await EditTokenAsync(client, itemId),
            ["suggestionId"] = reading.Id.ToString("D"),
            ["operationKey"] = Guid.NewGuid().ToString("N"),
            ["reason"] = "Not this vehicle."
        });

        Assert.Equal(HttpStatusCode.Redirect, dismissed.StatusCode);
        Assert.Equal(ImageVrmSuggestionDisposition.Dismissed, (await ReadingAsync(factory, reading)).Disposition);
        var after = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");
        Assert.Contains("The registration reading was dismissed.", after, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DismissOnAReadingThatIsNotASuggestionIsRefusedAndTheReadingStaysPending()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine());
        using var client = IntakeWebDriver.CreateClient(factory);
        var (itemId, reading) = await UploadUnidentifiedImageAsync(factory, client);
        Assert.Equal(VrmRecognitionOutcomeKind.NoReadableResult, reading.Outcome);

        var (_, html) = await RecordEditTestDriver.PressEditAsync(client, $"/Unidentified/{itemId:D}");
        Assert.Contains($"data-reading=\"{reading.Id:D}\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain($"id=\"dismiss-reason-{reading.Id:D}\"", html, StringComparison.Ordinal);

        using var refused = await PostAsync(client, $"/Unidentified/{itemId:D}?handler=DismissReading", new()
        {
            ["editLeaseToken"] = await EditTokenAsync(client, itemId),
            ["suggestionId"] = reading.Id.ToString("D"),
            ["operationKey"] = Guid.NewGuid().ToString("N"),
            ["reason"] = "No plate is visible."
        });

        Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
        Assert.Equal(ImageVrmSuggestionDisposition.Pending, (await ReadingAsync(factory, reading)).Disposition);
        var after = await IntakeWebDriver.GetHtmlAsync(client, $"/Unidentified/{itemId:D}");
        Assert.Contains(HtmlEncoder.Default.Encode(OperatorLabels.ActionNotApplied), after, StringComparison.Ordinal);
    }

    /// <summary>A lone uploaded image no confident read identified: its open item and its one reading.</summary>
    private static async Task<(Guid ItemId, ImageVrmSuggestion Reading)> UploadUnidentifiedImageAsync(
        IntakeWebApplicationFactory factory,
        HttpClient client)
    {
        var upload = await IntakeWebDriver.UploadAndProcessAsync(
            factory,
            client,
            "vehicle.png",
            "image/png",
            Convert.FromBase64String(MultiFormatFixture.TinyPngBase64),
            Guid.NewGuid().ToString("N"));
        var receiptId = IntakeWebDriver.ReceiptId(upload);
        await using var scope = factory.Services.CreateAsyncScope();
        var item = await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>()
            .GetByOriginAsync(UnidentifiedOrigin.Receipt(receiptId), CancellationToken.None);
        var open = Assert.IsType<UnidentifiedItem>(item);
        Assert.Equal(UnidentifiedState.Open, open.State);
        var reading = Assert.Single(await scope.ServiceProvider.GetRequiredService<IVrmSuggestionStore>()
            .ListForReceiptAsync(receiptId, CancellationToken.None));
        return (open.Id, reading);
    }

    private static async Task<ImageVrmSuggestion> ReadingAsync(
        IntakeWebApplicationFactory factory,
        ImageVrmSuggestion reading)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return Assert.Single(
            await scope.ServiceProvider.GetRequiredService<IVrmSuggestionStore>()
                .ListForReceiptAsync(reading.IntakeReceiptId, CancellationToken.None),
            candidate => candidate.Id == reading.Id);
    }

    internal static async Task<(Guid ReceiptId, Guid ItemId, string Reference)> SeedOpenItemAsync(
        IntakeWebApplicationFactory factory,
        UnidentifiedReasonCode reasonCode,
        IReadOnlyList<IntakeAssetRecord>? assets = null,
        Guid? sourceMessageId = null,
        IReadOnlyList<IntakeEvidence>? evidence = null,
        InstructionDraft? draft = null,
        IntakeSourceChannel channel = IntakeSourceChannel.ManualUpload,
        string? senderAddress = null)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var receivedAt = services.GetRequiredService<TimeProvider>().GetUtcNow();
        const string sourceHash = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        assets ??=
        [
            new(
                Guid.NewGuid(), "uploaded source", "unreadable-document.pdf", "application/pdf",
                IntakeAssetKind.Source, IntakeAssetDisposition.Source, 2048, sourceHash,
                "test-source-key", null, null, null, null)
        ];
        var identity = new IntakeSourceIdentity(channel, Guid.NewGuid().ToString("N"));
        if (sourceMessageId is { } messageId)
        {
            await using var db = await (await factory.DatabaseAsync).CreateContextAsync();
            var token = await db.RetainedMailboxMessages.Where(message => message.Id == messageId)
                .Select(message => message.ExternalReceiptToken).SingleAsync();
            identity = new(IntakeSourceChannel.Mailbox, token!);
        }
        var routeDecision = senderAddress is null
            ? null
            : new MailRouteEvaluationResult(
                MailRouteDisposition.NeedsSorting,
                null,
                [],
                "test route evaluation",
                "test-policy",
                1,
                [new(senderAddress, "transport")],
                [],
                new(senderAddress, "transport"));
        var receipt = await services.GetRequiredService<IIntakeReceiptStore>().StoreAsync(
            new IntakeReceiptDraft(
                "unreadable-document.pdf",
                "application/pdf",
                2048,
                sourceHash,
                identity,
                receivedAt,
                receivedAt,
                "test-actor",
                IntakeDecision.NeedsSorting,
                "test decision reason",
                evidence ?? [],
                [],
                draft,
                [],
                null,
                null,
                "test-reader",
                "1",
                null,
                null,
                Assets: assets,
                MailRouteDecision: routeDecision),
            CancellationToken.None);
        var confirmedAssetIds = assets
            .Where(asset => asset.CustodyState == IncomingArtifactCustodyState.Confirmed)
            .Select(asset => asset.Id)
            .ToArray();
        if (confirmedAssetIds.Length != 0)
        {
            // StoreAsync records receipt metadata; custody confirmation is a
            // separate persisted fact, so make the synthetic fixture honest.
            await using var context = await (await factory.DatabaseAsync).CreateContextAsync();
            await context.IntakeAssets
                .Where(asset => confirmedAssetIds.Contains(asset.Id))
                .ExecuteUpdateAsync(update => update
                    .SetProperty(asset => asset.CustodyStatus, "confirmed"));
        }
        var registered = await services.GetRequiredService<IRegisterUnidentified>().ExecuteAsync(
            new(
                UnidentifiedOrigin.Receipt(receipt.Id),
                reasonCode,
                "The document could not be read.",
                ActionActor.SystemWorker("test-worker"),
                $"unidentified-record-test:{Guid.NewGuid():N}",
                receivedAt)
            {
                SourceMessageId = sourceMessageId
            },
            CancellationToken.None);
        return (receipt.Id, registered.Item.Id, registered.Item.Reference);
    }

    private static async Task<(Guid ItemId, (Guid ReceiptId, IntakeAssetRecord Source, IntakeAssetRecord Photo) First, (Guid ReceiptId, IntakeAssetRecord Source, IntakeAssetRecord Photo) Second)> SeedGroupedPdfItemAsync(
        IntakeWebApplicationFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var receivedAt = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var groupId = Guid.NewGuid();
        var groupToken = Guid.NewGuid().ToString("N");
        var groupStore = services.GetRequiredService<IIntakeSubmissionGroupStore>();
        await groupStore.GetOrCreateAsync(
            groupId,
            IntakeSourceChannel.ManualUpload,
            groupToken,
            2,
            "test-actor",
            receivedAt,
            null,
            null,
            CancellationToken.None);

        var first = await StoreGroupedPdfReceiptAsync(0, "damage-report-one.pdf");
        var second = await StoreGroupedPdfReceiptAsync(1, "damage-report-two.pdf");
        var registered = await services.GetRequiredService<IRegisterUnidentified>().ExecuteAsync(
            new(
                UnidentifiedOrigin.SubmissionGroup(groupId),
                UnidentifiedReasonCode.NoUsableIdentification,
                "No readable registration was found in the photographs.",
                ActionActor.SystemWorker("test-worker"),
                $"unidentified-group-pdf-test:{Guid.NewGuid():N}",
                receivedAt),
            CancellationToken.None);
        return (registered.Item.Id, first, second);

        async Task<(Guid ReceiptId, IntakeAssetRecord Source, IntakeAssetRecord Photo)> StoreGroupedPdfReceiptAsync(
            int ordinal,
            string sourceFileName)
        {
            var sourceHash = ordinal == 0
                ? "1111111111111111111111111111111111111111111111111111111111111111"
                : "2222222222222222222222222222222222222222222222222222222222222222";
            var source = new IntakeAssetRecord(
                Guid.NewGuid(), "uploaded source", sourceFileName, "application/pdf",
                IntakeAssetKind.Source, IntakeAssetDisposition.Source, 2048, sourceHash,
                $"group-pdf-source-{ordinal}", null, null, null, null);
            var photo = new IntakeAssetRecord(
                Guid.NewGuid(), $"{sourceFileName}, page 1, image 1", $"damage-{ordinal + 1}.jpg", "image/jpeg",
                IntakeAssetKind.EmbeddedImage, IntakeAssetDisposition.Embedded, 121_652,
                ordinal == 0
                    ? "3333333333333333333333333333333333333333333333333333333333333333"
                    : "4444444444444444444444444444444444444444444444444444444444444444",
                $"group-pdf-photo-{ordinal}", 1, null, 547, 650,
                IncomingArtifactCustodyState.Confirmed);
            var sourceIdentity = new IntakeSourceIdentity(
                IntakeSourceChannel.ManualUpload,
                GroupedIntakeMemberToken.Create(groupToken, ordinal));
            var receipt = await services.GetRequiredService<IIntakeReceiptStore>().StoreAsync(
                new IntakeReceiptDraft(
                    sourceFileName,
                    "application/pdf",
                    source.ContentLength,
                    sourceHash,
                    sourceIdentity,
                    receivedAt,
                    receivedAt,
                    "test-actor",
                    IntakeDecision.NeedsSorting,
                    "test decision reason",
                    [], [], null, [], null, null, "test-reader", "1", null, null,
                    Assets: [source, photo]),
                CancellationToken.None);
            await using (var context = await (await factory.DatabaseAsync).CreateContextAsync())
            {
                await context.IntakeAssets
                    .Where(asset => asset.Id == photo.Id)
                    .ExecuteUpdateAsync(update => update
                        .SetProperty(asset => asset.CustodyStatus, "confirmed"));
            }
            var staged = new IntakeStagedReceipt(
                Guid.NewGuid(), sourceFileName, "application/pdf", source.ContentLength, sourceHash,
                sourceIdentity, receivedAt, "test-actor", $"group-pdf-staged-{ordinal}", receivedAt);
            var workStore = services.GetRequiredService<IIntakeWorkStore>();
            var received = await workStore.ReceiveAsync(
                staged,
                $"group-pdf-work:{ordinal}:{Guid.NewGuid():N}",
                CancellationToken.None);
            await groupStore.AddMemberAsync(groupId, ordinal, received, CancellationToken.None);
            // Processing claims follow the same durable dispatch transition
            // as the Worker path rather than claiming a newly received item.
            var dispatch = Assert.IsType<IntakeWorkItem>(await workStore.ClaimDispatchAsync(
                staged.Id, receivedAt, TimeSpan.FromMinutes(1), CancellationToken.None));
            await workStore.MarkDispatchedAsync(
                dispatch.Id, dispatch.LeaseToken!, receivedAt, CancellationToken.None);
            var claimed = await workStore.ClaimProcessingAsync(
                staged.Id, receivedAt, TimeSpan.FromMinutes(1), CancellationToken.None)
                ?? throw new InvalidOperationException("The test work item was not claimable.");
            await workStore.RecordEvaluationAsync(
                claimed.WorkItem.Id, claimed.WorkItem.LeaseToken!, receipt.Id, receivedAt, false, CancellationToken.None);
            await workStore.CompleteProcessingAsync(
                claimed.WorkItem.Id, claimed.WorkItem.LeaseToken!, receivedAt, CancellationToken.None);
            return (receipt.Id, source, photo);
        }
    }

    private static async Task<Guid> SeedGroupItemAsync(
        IntakeWebApplicationFactory factory,
        Guid groupId,
        IntakeSourceChannel channel)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var receivedAt = services.GetRequiredService<TimeProvider>().GetUtcNow();
        await services.GetRequiredService<IIntakeSubmissionGroupStore>().GetOrCreateAsync(
            groupId,
            channel,
            Guid.NewGuid().ToString("N"),
            1,
            "test-actor",
            receivedAt,
            null,
            cancellationToken: CancellationToken.None);
        var registered = await services.GetRequiredService<IRegisterUnidentified>().ExecuteAsync(
            new(
                UnidentifiedOrigin.SubmissionGroup(groupId),
                UnidentifiedReasonCode.NoUsableIdentification,
                "No readable registration was found.",
                ActionActor.SystemWorker("test-worker"),
                $"unidentified-group-page-test:{Guid.NewGuid():N}",
                receivedAt),
            CancellationToken.None);
        return registered.Item.Id;
    }

    private static async Task CloseItemAsync(IntakeWebApplicationFactory factory, Guid itemId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>();
        var item = await store.GetAsync(itemId, CancellationToken.None);
        var actor = ActionActor.Automation("test-worker");
        await RecordEditTestDriver.EditOnceAsync(
            scope.ServiceProvider,
            EditScopeKind.Unidentified,
            itemId,
            actor,
            token => store.ResolveAsync(
                new(
                    itemId,
                    item!.Version,
                    actor,
                    $"unidentified-close-source:{Guid.NewGuid():N}",
                    "Closed for source display test.",
                    UnidentifiedResolutionTargetKind.Closed,
                    CloseUnidentified.ClosedTargetId,
                    null,
                    IntakeWebApplicationFactory.FixedUtcNow)
                {
                    EditLeaseToken = token
                },
                CancellationToken.None));
    }

    private static void AssertSourceCell(string html, Guid rowId, string expectedSource)
    {
        var row = Regex.Match(
            html,
            $"<tr data-cases-row=\"{rowId:D}\"[^>]*>(?<cells>.*?)</tr>",
            RegexOptions.Singleline);
        Assert.True(row.Success, $"Cases row {rowId:D} was not rendered.");
        var cells = Regex.Matches(
            row.Groups["cells"].Value,
            "<td(?:\\s[^>]*)?>(?<cell>.*?)</td>",
            RegexOptions.Singleline);
        Assert.True(cells.Count >= 5, $"Cases row {rowId:D} has no Source cell.");
        var source = Regex.Replace(cells[4].Groups["cell"].Value, "<[^>]+>", string.Empty);
        Assert.Equal(expectedSource, WebUtility.HtmlDecode(source).Trim());
    }

    /// <summary>
    /// A grouped item whose first member holds two readings and whose second
    /// member holds one, read before either of the first member's. The reading
    /// ids come back in member order, each member's in time order.
    /// </summary>
    private static async Task<(Guid ItemId, Guid FirstReceiptId, Guid SecondReceiptId, Guid[] ReadingIdsInMemberOrder)> SeedGroupedReadingsAsync(
        IntakeWebApplicationFactory factory)
    {
        var (itemId, first, second) = await SeedGroupedPdfItemAsync(factory);
        var readAt = IntakeWebApplicationFactory.FixedUtcNow;
        var firstEarlier = await RecordReadingAsync(factory, first, "AB12CDE", readAt.AddMinutes(2));
        var firstLater = await RecordReadingAsync(factory, first, "CD34EFG", readAt.AddMinutes(3));
        var secondOnly = await RecordReadingAsync(factory, second, "EF56GHJ", readAt.AddMinutes(1));
        return (itemId, first.ReceiptId, second.ReceiptId, [firstEarlier, firstLater, secondOnly]);
    }

    private static async Task<Guid> RecordReadingAsync(
        IntakeWebApplicationFactory factory,
        (Guid ReceiptId, IntakeAssetRecord Source, IntakeAssetRecord Photo) member,
        string registration,
        DateTimeOffset occurredAtUtc)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var suggestion = await scope.ServiceProvider.GetRequiredService<IVrmSuggestionStore>().RecordAsync(
            new ImageVrmSuggestionDraft(
                member.ReceiptId,
                member.Photo.Id,
                member.Photo.StorageKey,
                member.Photo.ContentHash,
                "test-engine",
                "1",
                "test-models",
                VrmRecognitionOutcomeKind.Suggested,
                registration,
                0.95,
                null,
                null,
                $"unidentified-reading-test:{Guid.NewGuid():N}"),
            CancellationToken.None);
        // The factory's clock is fixed, so each reading is given its own time.
        await using var context = await (await factory.DatabaseAsync).CreateContextAsync();
        await context.ImageVrmSuggestions
            .Where(item => item.Id == suggestion.Id)
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.OccurredAtUtc, occurredAtUtc));
        return suggestion.Id;
    }

    internal static async Task CloseAsync(IntakeWebApplicationFactory factory, HttpClient client, Guid itemId)
    {
        using var closed = await PostAsync(client, $"/Unidentified/{itemId:D}?handler=Close", new()
        {
            ["editLeaseToken"] = await EditTokenAsync(client, itemId),
            ["expectedVersion"] = (await VersionAsync(factory, itemId)).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["operationKey"] = Guid.NewGuid().ToString("N"),
            ["reason"] = "Not our instruction"
        });
        Assert.Equal(HttpStatusCode.Redirect, closed.StatusCode);
    }

    /// <summary>
    /// A retained e-mail the material came in, in an approved mailbox that is
    /// Outgoing and send-ready, or Incoming only.
    /// </summary>
    internal static async Task<Guid> SeedSourceMessageAsync(IntakeWebApplicationFactory factory, bool sendReady)
    {
        const string graphId = "unidentified-source";
        const string address = "desk@collisionengineers.co.uk";
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var nowUtc = services.GetRequiredService<TimeProvider>().GetUtcNow();
        Guid mailboxId;
        await using (var context = await (await factory.DatabaseAsync).CreateContextAsync())
        {
            mailboxId = await TestMailboxId.EnsureApprovedAsync(context, graphId, address, nowUtc.AddDays(-1));
            await context.SaveChangesAsync();
            var mailbox = await context.ApprovedMailboxes.SingleAsync(item => item.Id == mailboxId);
            mailbox.AllowOutgoing = sendReady;
            mailbox.SentFolderIdentity = "sent-items";
            mailbox.MailboxGeneration = Math.Max(1, mailbox.MailboxGeneration);
            await context.SaveChangesAsync();
        }

        var immutableId = $"{graphId}-{Guid.NewGuid():N}";
        await services.GetRequiredService<EfRetainedMailboxMessageStore>().RetainAsync(
            new(
                mailboxId,
                address,
                immutableId,
                $"{graphId.Length}:{graphId}{immutableId}",
                nowUtc.AddMinutes(-5),
                1024,
                new string('A', 64),
                new(
                    "inbox",
                    $"conversation-{immutableId}",
                    $"<{immutableId}@example.invalid>",
                    [],
                    "sender@example.invalid",
                    "A Sender",
                    [address],
                    [],
                    [],
                    "Unreadable instruction",
                    "Please see the attached file.",
                    [],
                    IsRead: false),
                nowUtc),
            CancellationToken.None);

        await using var readContext = await (await factory.DatabaseAsync).CreateContextAsync();
        return await readContext.RetainedMailboxMessages
            .Where(item => item.ImmutableMessageId == immutableId)
            .Select(item => item.Id)
            .SingleAsync();
    }

    /// <summary>Edit, pressed on the item's page; an edit already standing is carried on.</summary>
    private static async Task<string> EditTokenAsync(HttpClient client, Guid itemId) =>
        (await RecordEditTestDriver.PressEditAsync(client, $"/Unidentified/{itemId:D}")).Token;

    private static async Task<long> VersionAsync(IntakeWebApplicationFactory factory, Guid itemId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var item = await scope.ServiceProvider.GetRequiredService<IUnidentifiedStore>().GetAsync(itemId, CancellationToken.None);
        return item!.Version;
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, Dictionary<string, string> fields)
    {
        fields["__RequestVerificationToken"] = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        return await client.PostAsync(path, new FormUrlEncodedContent(fields));
    }
}
