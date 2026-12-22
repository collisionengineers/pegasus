using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;

using static Pegasus.IntegrationTests.CaseWebTestSupport;

namespace Pegasus.IntegrationTests;

[Trait("Category", "SqlServer")]
public sealed class CaseReportApprovalWebTests
{
    /// <summary>
    /// B05/B09: the artifact download reopens the confirmed artifact's
    /// immutable bytes through <see cref="IGeneratedCaseArtifactStore"/> and
    /// hands the stream to the file result, which owns it. The response must
    /// carry every byte, so the stream cannot be disposed before MVC writes
    /// it, and it must be disposed once the response is written.
    /// </summary>
    [Fact]
    public async Task GeneratedArtifactDownloadWritesTheImmutableBytesAndDisposesTheStreamAfterTheResponse()
    {
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        var store = new RecordingCaseDetailsStore();
        var artifacts = new RecordingGeneratedArtifactStore();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                Substitute<IGetCaseEditBasis>(services, store);
                Substitute<IGetCasePageFrame>(services, store);
                Substitute<IGetAssessmentAccess>(services, new FakeGetAssessmentAccess(canOpen: true));
                Substitute<IGeneratedCaseArtifactStore>(services, artifacts);
            }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });
        client.DefaultRequestHeaders.Add("X-Test-Roles", "User");
        var generationId = Guid.NewGuid();
        var artifactId = Guid.NewGuid();

        using var response = await client.GetAsync(
            $"/Cases/{store.CaseId:D}?handler=GeneratedArtifact&generationId={generationId:D}&artifactId={artifactId:D}");
        var body = await response.Content.ReadAsByteArrayAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/pdf", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(
            RecordingGeneratedArtifactStore.FileName,
            response.Content.Headers.ContentDisposition?.FileNameStar);
        Assert.Equal(artifacts.Bytes, body);
        var opened = Assert.IsType<DisposalTrackingStream>(artifacts.Opened);
        Assert.True(opened.Disposed, "The file result owns the artifact stream and disposes it after the body is written.");
        var request = Assert.Single(artifacts.Requests);
        Assert.Equal(store.CaseId, request.CaseId);
        Assert.Equal(generationId, request.GenerationId);
        Assert.Equal(artifactId, request.ArtifactId);
        Assert.Equal(ActorKind.Staff, request.Actor.Kind);
    }

    /// <summary>
    /// Outside the report journey's open states the page does not reach the
    /// store at all: the guard answers first.
    /// </summary>
    [Fact]
    public async Task GeneratedArtifactDownloadIsNotFoundOutsideTheReportJourney()
    {
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        var store = new RecordingCaseDetailsStore();
        var artifacts = new RecordingGeneratedArtifactStore();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                Substitute<IGetCaseEditBasis>(services, store);
                Substitute<IGetCasePageFrame>(services, store);
                Substitute<IGetAssessmentAccess>(services, new FakeGetAssessmentAccess(canOpen: false));
                Substitute<IGeneratedCaseArtifactStore>(services, artifacts);
            }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });
        client.DefaultRequestHeaders.Add("X-Test-Roles", "User");

        using var response = await client.GetAsync(
            $"/Cases/{store.CaseId:D}?handler=GeneratedArtifact&generationId={Guid.NewGuid():D}&artifactId={Guid.NewGuid():D}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(artifacts.Requests);
    }

    private sealed class RecordingGeneratedArtifactStore : IGeneratedCaseArtifactStore
    {
        public const string FileName = "QDOS3100042-assessment-report.pdf";

        public byte[] Bytes { get; } = [0x25, 0x50, 0x44, 0x46, 0x2D, 0x31, 0x2E, 0x37, 0x0A, 1, 2, 3, 4, 5];

        public DisposalTrackingStream? Opened { get; private set; }

        public List<(ActionActor Actor, Guid CaseId, Guid GenerationId, Guid ArtifactId)> Requests { get; } = [];

        public Task<LogicalDocumentContent> OpenForDeliveryAsync(
            ActionActor actor, Guid caseId, Guid generationId, Guid artifactId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task RecordDeliveredAsync(
            ActionActor actor, Guid caseId, Guid generationId, Guid artifactId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<LogicalDocumentContent> OpenAsync(
            ActionActor actor,
            Guid caseId,
            Guid generationId,
            Guid artifactId,
            CancellationToken cancellationToken)
        {
            Requests.Add((actor, caseId, generationId, artifactId));
            Opened = new DisposalTrackingStream(Bytes);
            return Task.FromResult(new LogicalDocumentContent(
                Opened,
                Guid.NewGuid(),
                Guid.NewGuid(),
                null,
                Convert.ToHexStringLower(SHA256.HashData(Bytes)),
                Bytes.Length,
                FileName,
                "application/pdf"));
        }
    }

    /// <summary>A read-only stream that records whether it was disposed.</summary>
    private sealed class DisposalTrackingStream(byte[] bytes) : MemoryStream(bytes, writable: false)
    {
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    [Theory]
    [InlineData(CaseLifecycleState.ReportPreparation, true)]
    [InlineData(CaseLifecycleState.ReportPreparation, false)]
    [InlineData(CaseLifecycleState.Review, true)]
    public async Task ReportSentNeedsAConfirmedGenerationBeforeOfferingDetectedEvidence(
        CaseLifecycleState state,
        bool hasEvidence)
    {
        var evidence = DetectedEvidence();
        var store = new RecordingCaseDetailsStore
        {
            State = state
        };
        using var workspace = await EnterEditModeAsync(
            store,
            services => Substitute<IAvailableReportSentEvidenceQueries>(
                services, new MatchingReportEvidenceQueries(hasEvidence ? [evidence] : [])));

        var html = await workspace.GetWorkspaceAsync();

        Assert.DoesNotContain("Mark report sent", RecordBar(html), StringComparison.Ordinal);
        Assert.DoesNotContain("handler=LinkReportEvidence", html, StringComparison.Ordinal);
        var visible = VisibleText(html);
        Assert.DoesNotContain("reports@collisionengineers.example", visible, StringComparison.Ordinal);
        Assert.DoesNotContain("immutable-item-handle", visible, StringComparison.Ordinal);
        Assert.DoesNotContain("internet-message-handle", visible, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('b', 64), visible, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('c', 64), visible, StringComparison.Ordinal);
    }

    /// <summary>
    /// The Mark report sent dialog posts the confirmed generation, offers the
    /// send-ready mailboxes as From mailbox and asks which detected e-mail
    /// only when one mailbox has several matches; a single match is linked
    /// without asking.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ReportSentOfferShowsConfirmedGenerationAndMatchingDetectedEvidence(int matches)
    {
        var evidence = Enumerable.Range(0, matches)
            .Select(index => DetectedEvidence() with
            {
                SentAtUtc = new DateTimeOffset(2031, 5, 6, 9, index, 0, TimeSpan.Zero)
            })
            .ToArray();
        var mailbox = new ApprovedMailbox(
            Guid.NewGuid(),
            "reports@collisionengineers.example",
            [ApprovedMailboxRouteScope.Outgoing],
            "reports-mailbox",
            "inbox",
            "sent-items",
            IdentityIsBound: true,
            ActivatedAtUtc: new DateTimeOffset(2031, 5, 1, 9, 0, 0, TimeSpan.Zero),
            Version: 1,
            Generation: 1);
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportPreparation,
            AssignedEngineerId = Guid.NewGuid()
        };
        var generations = new CaseViewsWebTests.ReportsPerWork(store.CaseId);
        using var workspace = await EnterEngineerEditModeAsync(
            store,
            services =>
            {
                Substitute<ICaseReportGenerationStore>(services, generations);
                Substitute<IAvailableReportSentEvidenceQueries>(services, new MatchingReportEvidenceQueries(evidence));
                Substitute<IApprovedMailboxStore>(services, new ReportSenderMailboxes(mailbox));
            },
            keepDatabase: true);

        var html = await GetHtmlAsync(workspace.Client, $"/Cases/{store.CaseId:D}?view=inspection");
        var visible = VisibleText(html);

        Assert.Contains("Mark report sent", RecordBar(html), StringComparison.Ordinal);
        Assert.Contains("handler=MarkReportSent", html, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=LinkReportEvidence", html, StringComparison.Ordinal);
        Assert.Contains(
            $"name=\"generationId\" value=\"{generations.Inspection!.Id:D}\"",
            html,
            StringComparison.Ordinal);
        Assert.Contains($"<option value=\"{mailbox.Id:D}\">", html, StringComparison.Ordinal);
        Assert.Contains("reports@collisionengineers.example", visible, StringComparison.Ordinal);
        if (matches == 1)
        {
            Assert.DoesNotContain("name=\"evidenceId\"", html, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains("name=\"evidenceId\"", html, StringComparison.Ordinal);
            Assert.All(evidence, item => Assert.Contains(
                $"<option value=\"{item.EvidenceId:D}\" data-report-mailbox=\"{mailbox.Id:D}\">",
                html,
                StringComparison.Ordinal));
        }
        Assert.DoesNotContain("immutable-item-handle", visible, StringComparison.Ordinal);
        Assert.DoesNotContain("internet-message-handle", visible, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('b', 64), visible, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('c', 64), visible, StringComparison.Ordinal);
    }

    private static RetainedApprovedMailboxReportSentEvidence DetectedEvidence() => new(
        Guid.NewGuid(),
        "reports@collisionengineers.example",
        "sent-folder-handle",
        "immutable-item-handle",
        "internet-message-handle",
        "conversation-handle",
        "reply-chain-handle",
        "source-occurrence-handle",
        new string('b', 64),
        new string('c', 64),
        new DateTimeOffset(2031, 5, 6, 9, 0, 0, TimeSpan.Zero),
        new DateTimeOffset(2031, 5, 6, 9, 5, 0, TimeSpan.Zero),
        ActionActor.SystemWorker("sent-mail-worker"));

    private sealed class MatchingReportEvidenceQueries(
        RetainedApprovedMailboxReportSentEvidence[] evidence) : IAvailableReportSentEvidenceQueries
    {
        public Task<IReadOnlyList<RetainedApprovedMailboxReportSentEvidence>> ListForWorkAsync(
            Guid caseId,
            CaseWorkSelector work,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RetainedApprovedMailboxReportSentEvidence>>(evidence);

        public Task<IReadOnlyList<RetainedApprovedMailboxReportSentEvidence>> ListMatchingReportAsync(
            Guid caseId,
            CaseWorkSelector work,
            Guid generationId,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RetainedApprovedMailboxReportSentEvidence>>(evidence);
    }

    /// <summary>The send-ready mailboxes the report dialogs offer as From mailbox.</summary>
    private sealed class ReportSenderMailboxes(params ApprovedMailbox[] mailboxes) : IApprovedMailboxStore
    {
        public Task<IReadOnlyList<ApprovedMailbox>> ListAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ApprovedMailbox>>(mailboxes);

        public Task<ApprovedMailbox> UpdateAsync(
            UpdateApprovedMailboxRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> IsApprovedAsync(
            string mailboxAddress, ApprovedMailboxRouteScope routeScope, CancellationToken cancellationToken) =>
            Task.FromResult(mailboxes.Any(mailbox =>
                string.Equals(mailboxAddress, mailbox.Address, StringComparison.OrdinalIgnoreCase)
                && mailbox.RouteScopes.Contains(routeScope)));
    }

    /// <summary>
    /// D29/D30: the record is one scrolling page of ten sections in a fixed
    /// order. Every section has its stable host and its jump link, in that
    /// order, on every response.
    /// </summary>
}
