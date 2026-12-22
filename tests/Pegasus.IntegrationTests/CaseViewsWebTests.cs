using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Assessment;
using Pegasus.Core.CaseExport;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Operations;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;
using Pegasus.IntegrationTests.Reports;
using Pegasus.Web.Presentation;

using static Pegasus.IntegrationTests.CaseWebTestSupport;
using Frame = Pegasus.Web.Presentation.CaseWorkspaceLabels.Frame;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The two views of an Inspection Case once it has its Audit (v29
/// option 4, Stage 2 slice 7): the Views card heading the aside, the Audit
/// view by default, the Inspection view that reads and edits the primary work
/// (operator, 2 October 2026), the Report of each view, the Audit folder chip
/// in Files, and Create audit's dialog and in-place post.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class CaseViewsWebTests
{
    /// <summary>The recording store's Case/PO and the Audit report's reference.</summary>
    private const string Reference = "QDOS3100042";
    private const string AuditReference = "a.QDOS3100042";

    private static readonly DateTimeOffset InspectionSentAtUtc = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);

    /// <summary>An Inspection Case after Create audit: With Engineer on its Audit.</summary>
    private static RecordingCaseDetailsStore AuditedCase()
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportPreparation,
            SummaryCaseType = CaseType.Inspection
        };
        store.GiveAudit(InspectionSentAtUtc);
        return store;
    }

    /// <summary>An Inspection Case whose Inspection report is sent, with its Engineer.</summary>
    private static RecordingCaseDetailsStore SentCase(Guid engineerId) => new()
    {
        State = CaseLifecycleState.ReportSent,
        SummaryCaseType = CaseType.Inspection,
        AssignedEngineerId = engineerId,
        ReportSentEvidence = SentEvidence(InspectionSentAtUtc)
    };

    private static CaseWorkSet DeclaredSendWork(Guid caseId, DateTimeOffset markedAtUtc) => new(
        new CaseWork(
            caseId,
            caseId,
            CaseWorkKind.Primary,
            markedAtUtc,
            DeclaredReportSent: new DeclaredReportSend(
                Guid.NewGuid(), caseId, ReportSendChannel.WhatsApp, null, null, markedAtUtc,
                nameof(ActorKind.Staff), Guid.NewGuid().ToString("D"), false, Guid.NewGuid(), Guid.NewGuid())),
        null);

    [Fact]
    public async Task ACaseWithoutAnAuditHasNoViewsCardAndIgnoresTheView()
    {
        var store = new RecordingCaseDetailsStore { SummaryCaseType = CaseType.Inspection };
        using var host = new ReadingHost(store);

        var html = await host.ReadAsync($"/Cases/{store.CaseId:D}?view=inspection");

        Assert.DoesNotContain("data-case-views", html, StringComparison.Ordinal);
        // Razor keeps a data- attribute whose value is null, empty: no view is named.
        Assert.DoesNotMatch("data-case-view=\"[^\"]", html);
        Assert.Contains("data-section-edit=", html, StringComparison.Ordinal);
        Assert.Contains("data-case-edit-form", RecordBar(html), StringComparison.Ordinal);
        // No form names a view the Case does not have.
        Assert.DoesNotContain("name=\"view\" value=\"inspection\"", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// Linked cases (operator, 7 October 2026): a linked Triage Case is listed
    /// in its own aside card, after Views and before Figures, as its t. Case/PO
    /// link, its state chip and its current finding. A Case with nothing linked
    /// has no card.
    /// </summary>
    [Fact]
    public async Task LinkedTriageCasesAreListedInTheirOwnAsideCard()
    {
        var unlinked = new RecordingCaseDetailsStore { SummaryCaseType = CaseType.Inspection };
        using (var unlinkedHost = new ReadingHost(unlinked))
        {
            Assert.DoesNotContain(
                "data-case-linked-triage",
                await unlinkedHost.ReadAsync($"/Cases/{unlinked.CaseId:D}"),
                StringComparison.Ordinal);
        }

        var triageId = Guid.NewGuid();
        var store = AuditedCase();
        store.LinkedTriage =
        [
            new(triageId, "t.QDOS3100041", Pegasus.Core.Triage.TriageState.Completed,
                Pegasus.Core.Triage.RoadworthinessFinding.Roadworthy,
                Pegasus.Core.Triage.AssessmentFinding.Repairable)
        ];
        using var host = new ReadingHost(store);

        var html = await host.ReadAsync($"/Cases/{store.CaseId:D}");

        var cardAt = html.IndexOf("<section class=\"panel context-card\" data-case-linked-triage>", StringComparison.Ordinal);
        Assert.True(cardAt > html.IndexOf("data-case-views>", StringComparison.Ordinal), "Linked cases must follow Views.");
        Assert.True(cardAt < html.IndexOf("data-figures>", StringComparison.Ordinal), "Linked cases must precede Figures.");
        var card = html[cardAt..html.IndexOf("</section>", cardAt, StringComparison.Ordinal)];
        Assert.Contains($"<h2>{Frame.LinkedCases}</h2>", card, StringComparison.Ordinal);
        Assert.Contains($"<a href=\"/Cases/{triageId:D}\">t.QDOS3100041</a>", card, StringComparison.Ordinal);
        Assert.Contains(
            Pegasus.Web.Pages.Cases.TriageCaseView.StateLabel(Pegasus.Core.Triage.TriageState.Completed),
            card,
            StringComparison.Ordinal);
        Assert.Contains(
            $"<span class=\"linked-finding\">{Pegasus.Web.Pages.Cases.TriageCaseView.RoadworthinessLabel(Pegasus.Core.Triage.RoadworthinessFinding.Roadworthy)}"
            + $" · {Pegasus.Web.Pages.Cases.TriageCaseView.AssessmentLabel(Pegasus.Core.Triage.AssessmentFinding.Repairable)}</span>",
            card,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task AStandaloneAuditHasOneView()
    {
        var store = new RecordingCaseDetailsStore { SummaryCaseType = CaseType.Audit };
        using var host = new ReadingHost(store);

        var html = await host.ReadAsync($"/Cases/{store.CaseId:D}?view=inspection");

        Assert.DoesNotContain("data-case-views", html, StringComparison.Ordinal);
        Assert.Contains("data-section-edit=", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// Once the Case has its Audit, the Views card is the aside's first card
    /// and the page opens on the Audit: its row reads plain with the Case's
    /// state chip exactly as the ribbon renders it, and the Inspection row is
    /// the link to <c>?view=inspection</c> with its Report sent chip.
    /// </summary>
    [Fact]
    public async Task TheViewsCardHeadsTheAsideAndTheCaseOpensOnItsAudit()
    {
        var store = AuditedCase();
        using var host = new ReadingHost(store);

        var html = await host.ReadAsync($"/Cases/{store.CaseId:D}");

        var asideStart = html.IndexOf("data-case-aside>", StringComparison.Ordinal);
        Assert.True(asideStart >= 0, "The aside is not rendered.");
        Assert.Equal(
            html.IndexOf("<section class=\"panel context-card\" data-case-views>", asideStart, StringComparison.Ordinal),
            html.IndexOf("<section", asideStart, StringComparison.Ordinal));
        var card = ViewsCard(html);
        Assert.Contains($"<h2>{Frame.Views}</h2>", card, StringComparison.Ordinal);

        var inspection = ViewRow(card, "inspection");
        Assert.Contains(
            $"<a href=\"/Cases/{store.CaseId:D}?view=inspection\">{Frame.InspectionView} · {Reference}</a>",
            inspection,
            StringComparison.Ordinal);
        Assert.Contains($"<span class=\"status status--green\">{OperatorLabels.CaseStage(CaseLifecycleState.ReportSent)}</span>", inspection, StringComparison.Ordinal);
        Assert.DoesNotContain("aria-current", inspection, StringComparison.Ordinal);

        var audit = ViewRow(card, "audit");
        Assert.Contains($"<span aria-current=\"page\">{Frame.AuditView} · {AuditReference}</span>", audit, StringComparison.Ordinal);
        Assert.DoesNotContain("href=", audit, StringComparison.Ordinal);
        Assert.Contains(RibbonStateChip(html), audit, StringComparison.Ordinal);

        Assert.Equal(CaseWorkSelector.Current, Assert.Single(store.PageFrameQueries).Work);
    }

    /// <summary>
    /// Create audit no longer waits for the Inspection report to be sent
    /// (operator, 1 October 2026): an Audit created before that leaves the
    /// Inspection row without a Report sent chip, never with one it did not earn.
    /// </summary>
    [Fact]
    public async Task TheInspectionRowHasNoSentChipWhenItsReportWasNeverSent()
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportPreparation,
            SummaryCaseType = CaseType.Inspection
        };
        store.GiveAudit(InspectionSentAtUtc, inspectionSent: false);
        using var host = new ReadingHost(store);

        var html = await host.ReadAsync($"/Cases/{store.CaseId:D}");

        var inspection = ViewRow(ViewsCard(html), "inspection");
        Assert.Contains($"{Frame.InspectionView} · {Reference}</a>", inspection, StringComparison.Ordinal);
        Assert.DoesNotContain(OperatorLabels.CaseStage(CaseLifecycleState.ReportSent), inspection, StringComparison.Ordinal);
        Assert.DoesNotContain("status--green", inspection, StringComparison.Ordinal);
        // Razor keeps a data- attribute whose value is null, empty: no view is named.
        Assert.DoesNotMatch("data-case-view=\"[^\"]", html);
        Assert.Contains("data-section-edit=", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// The Inspection view reads the primary work and edits it (operator,
    /// 2 October 2026): the ribbon's Edit and every section head's Edit, each
    /// claim naming the view, no read-only label anywhere, and its section
    /// links, Refresh and mounted bodies stay in the view.
    /// </summary>
    [Fact]
    public async Task TheInspectionViewReadsThePrimaryWorkAndOffersEdit()
    {
        var store = AuditedCase();
        using var host = new ReadingHost(store);

        var html = await host.ReadAsync($"/Cases/{store.CaseId:D}?view=inspection");

        Assert.Equal(CaseWorkSelector.Primary, Assert.Single(store.PageFrameQueries).Work);
        Assert.Contains("data-case-view=\"inspection\"", html, StringComparison.Ordinal);
        Assert.Contains("data-case-edit-form", RecordBar(html), StringComparison.Ordinal);
        Assert.DoesNotContain("Read-only · Audit created", html, StringComparison.Ordinal);
        foreach (var key in new[] { "overview", "claim", "inspection", "estimate", "settlement", "report" })
        {
            Assert.Contains($"data-section-edit=\"{key}\"", html, StringComparison.Ordinal);
            Assert.Matches(
                $"name=\"section\" value=\"{key}\" />\\s*<input type=\"hidden\" name=\"view\" value=\"inspection\" />",
                html);
            Assert.DoesNotContain($"data-section-availability=\"{key}\"", html, StringComparison.Ordinal);
        }

        var card = ViewsCard(html);
        Assert.Contains($"<span aria-current=\"page\">{Frame.InspectionView} · {Reference}</span>", ViewRow(card, "inspection"), StringComparison.Ordinal);
        Assert.Contains(
            $"<a href=\"/Cases/{store.CaseId:D}\">{Frame.AuditView} · {AuditReference}</a>",
            ViewRow(card, "audit"),
            StringComparison.Ordinal);

        Assert.Contains(
            $"href=\"/Cases/{store.CaseId:D}?section=claim&view=inspection#section-claim\"",
            html,
            StringComparison.Ordinal);
        // Refresh replays the view through the shared refresh button's field.
        Assert.Contains("<input type=\"hidden\" name=\"view\" value=\"inspection\" data-refresh-field=\"view\" />", html, StringComparison.Ordinal);

        var files = await host.ReadAsync($"/Cases/{store.CaseId:D}?view=inspection&section=files");
        Assert.DoesNotContain("data-section-availability=\"files\"", files, StringComparison.Ordinal);
        Assert.DoesNotContain("data-section-availability=\"notes\"", files, StringComparison.Ordinal);

        var vehicle = await host.ReadAsync($"/Cases/{store.CaseId:D}/Section?section=vehicle&view=inspection");
        Assert.Equal(CaseWorkSelector.Primary, store.VehicleSectionQueries[^1].Work);
        Assert.Contains("data-section-edit=\"vehicle\"", vehicle, StringComparison.Ordinal);
        Assert.Contains("<input type=\"hidden\" name=\"view\" value=\"inspection\" />", vehicle, StringComparison.Ordinal);
        var audited = await host.ReadAsync($"/Cases/{store.CaseId:D}/Section?section=vehicle");
        Assert.Equal(CaseWorkSelector.Current, store.VehicleSectionQueries[^1].Work);
        Assert.Contains("data-section-edit=\"vehicle\"", audited, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"view\" value=\"inspection\"", audited, StringComparison.Ordinal);
    }

    /// <summary>
    /// What a Case is missing is read from its first report, so on the second
    /// report's view an item a field clears opens the first report at that
    /// field, and an item cleared in Files, which both share, jumps there. A
    /// Case with one report names no view.
    /// </summary>
    [Theory]
    [InlineData(CaseType.Inspection, "inspection")]
    [InlineData(CaseType.Audit, "primary")]
    public async Task AMissingFieldOpensTheFirstReportFromTheSecond(CaseType caseType, string view)
    {
        var store = caseType == CaseType.Audit ? PairedStandaloneAudit() : AuditedCase();
        store.State = CaseLifecycleState.NotReady;
        var missing = new CaseReadinessEvaluation(
            [.. CaseReadiness.Items.Where(item => item.Key is CaseReadinessItemKey.VehicleMileage or CaseReadinessItemKey.Images)],
            "test",
            1);
        var data = (await store.GetAsync(store.CaseId, CaseWorkSelector.Current, CancellationToken.None))!;
        store.DataOverride = data with { Completeness = data.Completeness with { Evaluation = missing } };
        using var host = new ReadingHost(store);

        var html = await host.ReadAsync($"/Cases/{store.CaseId:D}");

        var place = $"/Cases/{store.CaseId:D}?section=vehicle&view={view}&field={CaseDataFieldNames.VehicleMileage}";
        Assert.Contains($"<a class=\"btn next-step-go\" href=\"{place}\">", html, StringComparison.Ordinal);
        Assert.Contains($"<a class=\"blocker-name\" href=\"{place}\">Vehicle mileage missing</a>", html, StringComparison.Ordinal);
        Assert.Matches(
            "<a class=\"blocker-name\"[^>]*data-section-jump=\"files\"[^>]*>Images missing</a>", html);

        var original = Guid.NewGuid().ToString("D");
        var mileage = CaseRequirement.Of(missing, caseType, hasAudit: true).Single(item => item.Field is not null);
        Assert.Equal($"/Cases/{store.CaseId:D}?section=vehicle&original={original}&view={view}&field={CaseDataFieldNames.VehicleMileage}",
            mileage.Href(store.CaseId, original));

        var first = await host.ReadAsync(place);
        Assert.Equal(CaseWorkSelector.Primary, store.PageFrameQueries[^1].Work);
        Assert.Contains($"data-field=\"{CaseDataFieldNames.VehicleMileage}\"", first, StringComparison.Ordinal);

        Assert.Equal(
            new[]
            {
                $"/Cases/{store.CaseId:D}?section=vehicle&field={CaseDataFieldNames.VehicleMileage}",
                $"/Cases/{store.CaseId:D}?section=files#case-files-images"
            },
            CaseRequirement.Of(missing, caseType, hasAudit: false).Select(item => item.Href(store.CaseId)));
    }

    /// <summary>
    /// The lease is Case-wide (Decisions answer 3), and its holder at
    /// <c>?view=inspection</c> edits the Inspection there (operator, 2 October
    /// 2026): the Case form names the view, and a save posted from it writes
    /// the primary work and returns to the Inspection view.
    /// </summary>
    [Fact]
    public async Task TheLeaseHolderSavesThePrimaryWorkFromTheInspectionView()
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportPreparation,
            SummaryCaseType = CaseType.Inspection,
            AcceptWorkspaceSaves = true
        };
        store.GiveAudit(InspectionSentAtUtc);
        using var workspace = await EnterEditModeAsync(store, services =>
            Substitute<ISaveCaseWorkspace>(services, store));

        var html = WebUtility.HtmlDecode(await GetHtmlAsync(workspace.Client, $"/Cases/{store.CaseId:D}?view=inspection"));

        var bar = RecordBar(html);
        Assert.Contains($">{Frame.Editing}</span>", bar, StringComparison.Ordinal);
        Assert.Contains("data-case-done", bar, StringComparison.Ordinal);
        Assert.Contains("data-case-save-now", bar, StringComparison.Ordinal);
        Assert.Contains("data-case-actions", bar, StringComparison.Ordinal);
        Assert.Contains("id=\"case-edit-form\"", html, StringComparison.Ordinal);
        Assert.Contains("form=\"case-edit-form\"", MainColumn(html), StringComparison.Ordinal);
        Assert.Matches(
            "(?s)id=\"case-edit-form\"[^>]*>(?:(?!</form>).)*<input type=\"hidden\" name=\"view\" value=\"inspection\" />",
            html);
        Assert.DoesNotContain("Read-only · Audit created", html, StringComparison.Ordinal);

        using var saved = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=Save",
            workspace.MutationForm(
                Guid.NewGuid().ToString("N"),
                "Inspection corrected",
                ("claimantName", "Inspection claimant"),
                ("section", "claim"),
                ("view", "inspection")));

        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        Assert.Equal(
            $"/Cases/{store.CaseId:D}?section=claim&view=inspection",
            saved.Headers.Location?.OriginalString);
        Assert.Equal(CaseWorkSelector.Primary, Assert.Single(store.Saves).Work);
    }

    [Theory]
    [InlineData("113000")]
    [InlineData("")]
    public async Task ARefreshedOpenedPairDoesNotTurnAnUntouchedVehicleBoxIntoStaffMileage(string opened)
    {
        var store = new RecordingCaseDetailsStore { AcceptWorkspaceSaves = true };
        using var workspace = await EnterEditModeAsync(store, services => Substitute<ISaveCaseWorkspace>(services, store));
        using var saved = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=Save",
            workspace.MutationForm(Guid.NewGuid().ToString("N"), "Vehicle model corrected",
                ("section", "vehicle"), ("vehicleModel", "Updated model"),
                ("vehicleMileage", "68000"), ("vehicleMileageUnit", "miles"),
                ("mileageOpenedPresent", "true"), ("mileageOpened", opened),
                ("mileageUnitOpened", "miles"), ("mileageTyped", "false"), ("mileageScriptRan", "true")));
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        var request = Assert.Single(store.Saves);
        Assert.False(request.MileageTyped);
        Assert.True(request.MileageUnchangedSinceOpen);
    }

    /// <summary>
    /// One report per work (v29 P4): the Audit view's card carries a.{Case/PO}
    /// and shows the Audit report alone (operator, 2 October 2026); the
    /// Inspection view shows its own report, sent or not, with the same
    /// delivery and More menu the Audit view offers (operator, 2 October 2026).
    /// Each view's send form also offers the other work's report as its own
    /// unticked choice, so one email can carry both (operator, 12 October
    /// 2026); nothing else of the other report is shown.
    /// </summary>
    [Fact]
    public async Task EachViewShowsItsOwnReport()
    {
        var store = AuditedCase();
        var reports = new ReportsPerWork(store.CaseId);
        using var workspace = await EnterEngineerEditModeAsync(store, services =>
            Substitute<ICaseReportGenerationStore>(services, reports), keepDatabase: true);
        var sentLine = $"{Reference} · {OperatorLabels.CaseStage(CaseLifecycleState.ReportSent)} {OperatorLabels.OfficeTime(InspectionSentAtUtc)}";

        var auditHtml = WebUtility.HtmlDecode(await workspace.GetWorkspaceAsync());
        var auditReport = Section(auditHtml, "section-report-title");
        Assert.Contains($"<span class=\"mono\" data-report-reference>{AuditReference} · </span>", auditReport, StringComparison.Ordinal);
        Assert.DoesNotContain(sentLine, auditReport, StringComparison.Ordinal);
        // The send is the Send report dialog among the Case dialogs (v48);
        // the section offers it from its head and holds no form.
        var auditSend = SendDialog(auditHtml);
        AssertOffersOnlyTheOtherReportsChoice(auditSend, reports.Inspection!);
        Assert.Contains($"{AuditReference} · </span>", ReportStatus(auditReport), StringComparison.Ordinal);
        Assert.Contains("data-report-send-open", auditReport, StringComparison.Ordinal);
        Assert.DoesNotContain("data-send-report", auditReport, StringComparison.Ordinal);
        Assert.Contains("data-send-report", auditSend, StringComparison.Ordinal);
        Assert.Contains($"<p class=\"eyebrow\">Report · {AuditReference}</p>", auditSend, StringComparison.Ordinal);
        // The delivery message is the Case report delivery template (Report
        // Sending SOP wording), rendered for staff to edit before Send report.
        Assert.Matches(
            "<textarea[^>]*name=\"coveringMessage\"[^>]*data-report-message>[^<]*Please see attached report and fee note\\.[^<]*Kind Regards</textarea>",
            auditSend);
        Assert.Contains($"<input type=\"hidden\" name=\"generationId\" value=\"{reports.Audit!.Id:D}\" />", auditSend, StringComparison.Ordinal);

        var inspectionHtml = WebUtility.HtmlDecode(await GetHtmlAsync(workspace.Client, $"/Cases/{store.CaseId:D}?view=inspection"));
        var inspectionReport = Section(inspectionHtml, "section-report-title");
        var inspectionSend = SendDialog(inspectionHtml);
        // The sent report reads as its generation, as the Audit's does.
        Assert.DoesNotContain(sentLine, ReportStatus(inspectionReport), StringComparison.Ordinal);
        Assert.Contains("data-report-filing", ReportStatus(inspectionReport), StringComparison.Ordinal);
        Assert.Contains($"<input type=\"hidden\" name=\"generationId\" value=\"{reports.Inspection!.Id:D}\" />", inspectionSend, StringComparison.Ordinal);
        AssertOffersOnlyTheOtherReportsChoice(inspectionSend, reports.Audit!);
        Assert.DoesNotContain("data-report-reference", inspectionReport, StringComparison.Ordinal);
        Assert.Contains($"<p class=\"eyebrow\">Report · {Reference}</p>", inspectionSend, StringComparison.Ordinal);
        Assert.Contains("data-report-send-open", inspectionReport, StringComparison.Ordinal);
        Assert.Equal(
            auditReport.Contains("data-report-menu", StringComparison.Ordinal),
            inspectionReport.Contains("data-report-menu", StringComparison.Ordinal));
        Assert.Contains("<input type=\"hidden\" name=\"view\" value=\"inspection\" />", inspectionSend, StringComparison.Ordinal);
        Assert.Contains(CaseWorkSelector.Primary, reports.CurrentReads);
    }

    /// <summary>
    /// Files names the Audit's a. folder beside the Case folder, mirroring the
    /// Case chip's states and tones (operator, 24 September 2026).
    /// </summary>
    [Theory]
    [InlineData(CaseCustodyState.Confirmed, "audit-folder", "status--green", "Box audit · confirmed")]
    [InlineData(CaseCustodyState.Confirmed, null, "status--amber", "Box audit folder: unavailable")]
    [InlineData(CaseCustodyState.Pending, null, "status--amber", "Box audit folder: preparing")]
    [InlineData(CaseCustodyState.Failed, null, "status--red", "Box audit folder: unavailable")]
    public async Task FilesNamesTheAuditFolderAsTheCaseFolderIsNamed(
        CaseCustodyState state, string? remoteId, string tone, string text)
    {
        var store = AuditedCase();
        store.AuditCustodyState = state;
        store.AuditCustodyFolderRemoteId = remoteId;
        using var host = new ReadingHost(store);

        var files = Section(await host.ReadAsync($"/Cases/{store.CaseId:D}?section=files"), "section-files-title");

        Assert.Contains(
            $"<span class=\"status {tone} status--plain\" data-audit-custody-chip>{text}</span>",
            files,
            StringComparison.Ordinal);
        Assert.True(
            files.IndexOf("data-custody-chip", StringComparison.Ordinal)
                < files.IndexOf("data-audit-custody-chip", StringComparison.Ordinal),
            "The Audit folder's chip follows the Case folder's.");
    }

    [Fact]
    public async Task FilesHasNoAuditFolderChipWithoutAnAudit()
    {
        var store = new RecordingCaseDetailsStore { SummaryCaseType = CaseType.Inspection };
        using var host = new ReadingHost(store);

        var files = Section(await host.ReadAsync($"/Cases/{store.CaseId:D}?section=files"), "section-files-title");

        Assert.Contains("data-custody-chip", files, StringComparison.Ordinal);
        Assert.DoesNotContain("data-audit-custody-chip", files, StringComparison.Ordinal);
    }

    /// <summary>
    /// Decision D: the dialog states the Case, the Audit reference it gains
    /// and the Engineer; there is no Outcome row and no reason.
    /// </summary>
    [Fact]
    public async Task CreateAuditStatesTheCaseTheAuditReferenceAndTheEngineer()
    {
        var engineerId = Guid.NewGuid();
        var store = SentCase(engineerId);
        using var workspace = await EnterEditModeAsync(store, services =>
            Substitute<IStaffAccountQueries>(services, new StubStaffAccounts(engineerId, "Ed Mawdsley", StaffRole.Engineer)));

        var html = WebUtility.HtmlDecode(await workspace.GetWorkspaceAsync());

        Assert.Contains("data-create-audit", RecordBar(html), StringComparison.Ordinal);
        var dialog = Section(html, "case-create-audit-dialog-title");
        Assert.Contains("handler=CreateAudit", dialog, StringComparison.Ordinal);
        Assert.Contains($"<dt>{Frame.AuditDialogCase}</dt><dd class=\"mono\">{Reference}</dd>", dialog, StringComparison.Ordinal);
        Assert.Contains($"<dt>{Frame.AuditReference}</dt><dd class=\"mono\" data-audit-reference>{AuditReference}</dd>", dialog, StringComparison.Ordinal);
        Assert.Contains(
            $"<dt>{OperatorLabels.CaseWorkspace.RibbonEngineer}</dt><dd data-audit-engineer>Ed Mawdsley</dd>",
            dialog,
            StringComparison.Ordinal);
        Assert.DoesNotContain("Outcome", dialog, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"reason\"", dialog, StringComparison.Ordinal);
    }

    /// <summary>
    /// Where the assessment cannot open, the sign-off list the report snapshot
    /// already read this request is reused (efficiency A2-09): the page
    /// reads it a second time only when no snapshot ran. The assigned
    /// Engineer's name is read through the cached name read (A1-04).
    /// </summary>
    [Theory]
    [InlineData("a", true, 0)]
    [InlineData("b", false, 1)]
    public async Task TheSignOffListTheSnapshotReadIsNotReadAgain(string row, bool snapshotRuns, int expectedListReads)
    {
        Assert.NotEmpty(row);
        var engineerId = Guid.NewGuid();
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.Held,
            AssignedEngineerId = engineerId
        };
        var staff = new CountingStaffAccounts(engineerId, "Ed Mawdsley");
        using var host = new ReadingHost(store, services =>
        {
            Substitute<IStaffAccountQueries>(services, staff);
            if (snapshotRuns)
            {
                Substitute<ICaseReportSnapshotSource>(
                    services,
                    new AssessmentReportDraftWebTests.FakeProjectionSource(
                        AssessmentReportDraftWebTests.ReadyInput(store.CaseId)));
            }
        });

        _ = await host.ReadAsync($"/Cases/{store.CaseId:D}");

        Assert.Equal(expectedListReads, staff.SignOffListReads);
        Assert.Equal(1, staff.EngineerNameReads);
        Assert.Equal(0, staff.SummaryReads);
    }

    [Fact]
    public async Task UndoAuditUsesTheReasonDialogAndNamesTheWorkThatWasShown()
    {
        var store = AuditedCase();
        var work = store.Works!.Audit!;
        var undo = new RecordingUndoAudit();
        using var workspace = await EnterEditModeAsync(store, services =>
            Substitute<IUndoAuditStore>(services, undo));
        var page = await workspace.GetWorkspaceAsync();
        Assert.Contains("data-dialog-open=\"case-undo-audit-dialog\"", page, StringComparison.Ordinal);
        Assert.Contains($"name=\"auditWorkId\" value=\"{work.Id:D}\"", page, StringComparison.Ordinal);
        Assert.Contains("case-undo-audit-dialog_reason", page, StringComparison.Ordinal);
        Assert.Contains("handler=UndoAudit", page, StringComparison.Ordinal);
        Assert.DoesNotContain(Frame.ReplacesUnsentReport, page, StringComparison.Ordinal);

        var confirmed = Guid.NewGuid();
        using var response = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=UndoAudit",
            Form(workspace.AntiforgeryToken,
                ("id", store.CaseId.ToString("D")),
                ("auditWorkId", work.Id.ToString("D")),
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", "6b6b6c6d6e6f60616263646566676869"),
                ("reason", "  Created in error  "),
                ("confirmedReplacement", confirmed.ToString("D")),
                ("editLeaseToken", store.LeaseToken)));
        AssertPrg(response, store.CaseId, expectedQuery: string.Empty);
        var request = Assert.Single(undo.Requests);
        Assert.Equal("Created in error", request.Reason);
        Assert.Equal(work.Id, request.AuditWorkId);
        Assert.True(request is { ContinuesSession: true, RendersReplacement: true, ConfirmsReplacement: true });
        Assert.Equal(confirmed, request.ConfirmedReplacement);
        AssertClaimant(workspace, request.Actor);
    }

    [Theory]
    [InlineData(CaseLifecycleState.Held)]
    [InlineData(CaseLifecycleState.ReportSent)]
    public async Task AHoldOrASentAuditRemovesUndo(CaseLifecycleState state)
    {
        var store = AuditedCase();
        store.State = state;
        using var host = new ReadingHost(store);
        Assert.DoesNotContain("case-undo-audit-dialog", await host.ReadAsync($"/Cases/{store.CaseId:D}"),
            StringComparison.Ordinal);
    }

    private sealed class RecordingUndoAudit : IUndoAuditStore
    {
        public List<UndoAuditRequest> Requests { get; } = [];

        public Task<UndoAuditResult> UndoAsync(UndoAuditRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new UndoAuditResult(request.CaseId, request.AuditWorkId,
                AuditReference, CaseLifecycleState.ReportSent, false) { CommittedVersion = request.ExpectedVersion + 1 });
        }
    }

    /// <summary>
    /// The dialog's one primary posts the session's envelope to the use case
    /// and lands back on this Case's default view with no notice; a refusal
    /// stays on the Case with Core's approved reason.
    /// </summary>
    [Fact]
    public async Task CreateAuditPostsInPlaceWithoutANoticeOrStatesTheRefusal()
    {
        var store = SentCase(Guid.NewGuid());
        var createAudit = new RecordingCreateAudit();
        using var workspace = await EnterEditModeAsync(store, services =>
            Substitute<ICreateAudit>(services, createAudit));

        const string operationKey = "6a6b6c6d6e6f60616263646566676869";
        using var created = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=CreateAudit",
            Form(
                workspace.AntiforgeryToken,
                ("id", store.CaseId.ToString("D")),
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", operationKey),
                ("editLeaseToken", store.LeaseToken)));

        AssertPrg(created, store.CaseId, expectedQuery: string.Empty);
        var request = Assert.Single(createAudit.Requests);
        AssertClaimant(workspace, request.Actor);
        Assert.Equal(store.CaseId, request.CaseId);
        Assert.Equal(store.CaseVersion, request.ExpectedVersion);
        Assert.Equal(store.LeaseToken, request.EditLeaseToken);
        Assert.Equal(operationKey, request.OperationKey);
        Assert.DoesNotContain("data-confirmation", await workspace.GetWorkspaceAsync(), StringComparison.Ordinal);

        createAudit.Refusal = AuditRefusal.Held;
        using var refused = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}?handler=CreateAudit",
            Form(
                workspace.AntiforgeryToken,
                ("id", store.CaseId.ToString("D")),
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", "7a7b7c7d7e7f70717273747576777879"),
                ("editLeaseToken", store.LeaseToken)));

        AssertPrg(refused, store.CaseId, expectedQuery: string.Empty);
        var after = WebUtility.HtmlDecode(await workspace.GetWorkspaceAsync());
        Assert.Contains("A held case cannot have an audit created from it.", after, StringComparison.Ordinal);
        Assert.Single(createAudit.Requests);
    }

    [Fact]
    public async Task AReplacementKeepsTheSessionUsingTheTokenIssuedByCreateAudit()
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportPreparation, SummaryCaseType = CaseType.Inspection,
            AssignedEngineerId = Guid.NewGuid()
        };
        var audit = new RecordingCreateAudit { IssuedToken = store.LeaseToken };
        using var workspace = await EnterEditModeAsync(store, services => Substitute<ICreateAudit>(services, audit));
        var claims = store.Claims.Count;
        using var response = await workspace.Client.PostAsync($"/Cases/{store.CaseId:D}?handler=CreateAudit",
            Form(workspace.AntiforgeryToken, ("id", store.CaseId.ToString("D")),
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", Guid.NewGuid().ToString("N")), ("editLeaseToken", store.LeaseToken)));
        AssertPrg(response, store.CaseId, expectedQuery: string.Empty);
        Assert.Equal(claims, store.Claims.Count);
        Assert.True(Assert.Single(audit.Requests).ContinuesSession);
        Assert.Contains(Frame.Editing, await workspace.GetWorkspaceAsync(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChangedReplacementConfirmationUsesTheExistingReloadMessage(bool namedReport)
    {
        var store = SentCase(Guid.NewGuid());
        var audit = new RecordingCreateAudit { Conflict = true };
        using var workspace = await EnterEditModeAsync(store, services => Substitute<ICreateAudit>(services, audit));
        using var response = await workspace.Client.PostAsync($"/Cases/{store.CaseId:D}?handler=CreateAudit",
            Form(workspace.AntiforgeryToken, ("id", store.CaseId.ToString("D")),
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", Guid.NewGuid().ToString("N")), ("editLeaseToken", store.LeaseToken),
                ("confirmedReplacement", namedReport ? Guid.NewGuid().ToString("D") : string.Empty)));
        AssertPrg(response, store.CaseId, expectedQuery: string.Empty);
        Assert.Contains("The case action was not applied because the case changed, edit mode was lost, or the action is not permitted.",
            WebUtility.HtmlDecode(await workspace.GetWorkspaceAsync()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AReplayedCreateAuditKeepsTheCallersRetainedSessionWithoutResuming()
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportPreparation, SummaryCaseType = CaseType.Inspection,
            AssignedEngineerId = Guid.NewGuid()
        };
        var audit = new RecordingCreateAudit { Replay = true, RetainedToken = store.LeaseToken };
        using var workspace = await EnterEditModeAsync(store, services => Substitute<ICreateAudit>(services, audit));
        var resumes = store.Resumes.Count;
        using var response = await workspace.Client.PostAsync($"/Cases/{store.CaseId:D}?handler=CreateAudit",
            Form(workspace.AntiforgeryToken, ("id", store.CaseId.ToString("D")),
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", Guid.NewGuid().ToString("N")), ("editLeaseToken", store.LeaseToken)));
        AssertPrg(response, store.CaseId, expectedQuery: string.Empty);
        Assert.Equal(resumes, store.Resumes.Count);
        Assert.Contains(Frame.Editing, await workspace.GetWorkspaceAsync(), StringComparison.Ordinal);
    }

    /// <summary>
    /// The Inspection report still to be sent after Create audit (operator,
    /// 1 October 2026): the Inspection view sends it on its own
    /// work, its forms naming the view.
    /// </summary>
    [Fact]
    public async Task TheInspectionViewSendsItsReportWhileItAwaitsSending()
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportPreparation,
            SummaryCaseType = CaseType.Inspection
        };
        store.GiveAudit(InspectionSentAtUtc, inspectionSent: false);
        var reports = new ReportsPerWork(store.CaseId);
        var auditReportArtifact = reports.Audit!.Artifacts[0];
        reports.Audit = reports.Audit with
        {
            Artifacts =
            [
                auditReportArtifact,
                auditReportArtifact with { Id = Guid.NewGuid(), Kind = CaseReportArtifactKind.FeeNote }
            ]
        };
        using var workspace = await EnterEngineerEditModeAsync(store, services =>
            Substitute<ICaseReportGenerationStore>(services, reports), keepDatabase: true);

        var inspectionHtml = WebUtility.HtmlDecode(await GetHtmlAsync(workspace.Client, $"/Cases/{store.CaseId:D}?view=inspection"));
        var inspectionReport = Section(inspectionHtml, "section-report-title");
        var inspectionSend = SendDialog(inspectionHtml);
        // The other report's fee note waits for that report's tick (operator,
        // 13 December 2026): on first draw it cannot be ticked.
        Assert.Matches(
            "<input type=\"checkbox\" id=\"report-attach-other-feenote\" name=\"secondAttach\" value=\"FeeNote\" disabled\\s+data-report-attach-other-choice=\"FeeNote\"",
            inspectionSend);
        Assert.DoesNotContain(OperatorLabels.CaseStage(CaseLifecycleState.ReportSent), ReportStatus(inspectionReport), StringComparison.Ordinal);
        Assert.Contains("data-report-send-open", inspectionReport, StringComparison.Ordinal);
        Assert.Contains("data-send-report", inspectionSend, StringComparison.Ordinal);
        Assert.Contains("<input type=\"hidden\" name=\"view\" value=\"inspection\" />", inspectionSend, StringComparison.Ordinal);
        Assert.Contains($"<input type=\"hidden\" name=\"generationId\" value=\"{reports.Inspection!.Id:D}\" />", inspectionSend, StringComparison.Ordinal);
        AssertOffersOnlyTheOtherReportsChoice(inspectionSend, reports.Audit!);
        Assert.DoesNotContain("data-report-reference", inspectionReport, StringComparison.Ordinal);
        Assert.Contains(CaseWorkSelector.Primary, reports.CurrentReads);
    }

    /// <summary>
    /// The Next action is the viewed work's (operator, 2 October 2026): the
    /// Inspection view states the Inspection report's own step, its link
    /// staying in that view, and nothing once a send of that report is
    /// accepted, before its Sent item is observed (operator, 12 October
    /// 2026); the Audit view states the Audit's step as before.
    /// </summary>
    [Fact]
    public async Task TheInspectionViewsNextActionIsTheInspectionReports()
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportPreparation,
            SummaryCaseType = CaseType.Inspection,
            AssignedEngineerId = Guid.NewGuid()
        };
        store.GiveAudit(InspectionSentAtUtc, inspectionSent: false);
        var reports = new ReportsPerWork(store.CaseId) { Inspection = null };
        var sends = new SendsPerWork();
        using var host = new ReadingHost(store, services =>
        {
            Substitute<ICaseReportGenerationStore>(services, reports);
            Substitute<ICaseReportSendHistoryQueries>(services, sends);
            Substitute<ICaseReportSnapshotSource>(
                services,
                new AssessmentReportDraftWebTests.FakeProjectionSource(AssessmentReportDraftWebTests.ReadyInput(store.CaseId)));
        });
        var inspectionPath = $"/Cases/{store.CaseId:D}?view=inspection";

        // No Inspection generation yet: Generate report, in the Inspection view.
        var next = NextAction(await host.ReadAsync(inspectionPath));
        Assert.Contains($"<strong data-next-label>{CaseWorkspaceLabels.ReportDelivery.GenerateReport}</strong>", next, StringComparison.Ordinal);
        Assert.Contains($"href=\"/Cases/{store.CaseId:D}?section=report&view=inspection#section-report\"", next, StringComparison.Ordinal);
        Assert.Contains("data-section-jump=\"report\"", next, StringComparison.Ordinal);
        Assert.DoesNotContain("data-report-not-ready", next, StringComparison.Ordinal);

        // The Audit's own step is untouched by the Inspection's: its stored
        // report awaits delivery, and its link lands on the Audit view.
        var auditNext = NextAction(await host.ReadAsync($"/Cases/{store.CaseId:D}"));
        Assert.Contains($"<strong data-next-label>{CaseWorkspaceLabels.ReportDelivery.SendReport}</strong>", auditNext, StringComparison.Ordinal);
        Assert.Contains($"href=\"/Cases/{store.CaseId:D}?section=report#section-report\"", auditNext, StringComparison.Ordinal);

        // The Inspection report stored: its delivery is the step.
        reports.Inspection = ReportsPerWork.Generation(store.CaseId, Reference, CaseWorkKind.Primary);
        next = NextAction(await host.ReadAsync(inspectionPath));
        Assert.Contains($"<strong data-next-label>{CaseWorkspaceLabels.ReportDelivery.SendReport}</strong>", next, StringComparison.Ordinal);
        Assert.Contains("view=inspection#section-report", next, StringComparison.Ordinal);

        // A send of the Inspection report accepted, its Sent item not yet
        // observed: nothing more for the Inspection, and the Audit still
        // sends its own.
        sends.Inspection = 1;
        AssertNoNextActionCard(await host.ReadAsync(inspectionPath));
        auditNext = NextAction(await host.ReadAsync($"/Cases/{store.CaseId:D}"));
        Assert.Contains($"<strong data-next-label>{CaseWorkspaceLabels.ReportDelivery.SendReport}</strong>", auditNext, StringComparison.Ordinal);

        // A send of the Audit report accepted: the Audit's step is done too,
        // and its card is not drawn.
        sends.Audit = 1;
        AssertNoNextActionCard(await host.ReadAsync($"/Cases/{store.CaseId:D}"));

        // The Inspection report's Sent item observed: still nothing.
        sends.Inspection = 0;
        store.GiveAudit(InspectionSentAtUtc, inspectionSent: true);
        AssertNoNextActionCard(await host.ReadAsync(inspectionPath));
    }

    /// <summary>
    /// A commit on the Inspection view answers with the aside the page would
    /// draw: an Inspection report marked sent has no Send report step there,
    /// though the answer reads no send history.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACommitOnTheInspectionViewKeepsAMarkedReportsNextAction(bool marked)
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportPreparation,
            SummaryCaseType = CaseType.Inspection,
            AssignedEngineerId = Guid.NewGuid(),
            AcceptWorkspaceSaves = true
        };
        store.Works = new(
            new CaseWork(
                store.CaseId,
                store.CaseId,
                CaseWorkKind.Primary,
                InspectionSentAtUtc.AddDays(-3),
                DeclaredReportSent: marked
                    ? new DeclaredReportSend(
                        Guid.NewGuid(), store.CaseId, ReportSendChannel.WhatsApp, null, null, InspectionSentAtUtc,
                        nameof(ActorKind.Staff), Guid.NewGuid().ToString("D"), false, Guid.NewGuid(), Guid.NewGuid())
                    : null),
            new CaseWork(Guid.NewGuid(), store.CaseId, CaseWorkKind.Audit, InspectionSentAtUtc.AddDays(1)));
        using var workspace = await EnterEngineerEditModeAsync(store, services =>
        {
            Substitute<ISaveCaseWorkspace>(services, store);
            Substitute<ICaseReportGenerationStore>(services, new ReportsPerWork(store.CaseId));
            Substitute<ICaseReportSnapshotSource>(
                services,
                new AssessmentReportDraftWebTests.FakeProjectionSource(AssessmentReportDraftWebTests.ReadyInput(store.CaseId)));
        }, keepDatabase: true);

        using var request = new HttpRequestMessage(HttpMethod.Post, $"/Cases/{store.CaseId:D}?handler=Save")
        {
            Content = workspace.MutationForm(
                Guid.NewGuid().ToString("N"),
                "Inspection corrected",
                ("claimantName", "Inspection claimant"),
                ("section", "claim"),
                ("view", "inspection"))
        };
        request.Headers.Add("X-Requested-With", "fetch");
        request.Headers.Accept.ParseAdd("text/html");
        using var response = await workspace.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var answer = await response.Content.ReadAsStringAsync();
        Assert.Contains("data-case-aside", answer, StringComparison.Ordinal);
        var sendStep = $"<strong data-next-label>{CaseWorkspaceLabels.ReportDelivery.SendReport}</strong>";
        if (marked)
        {
            Assert.DoesNotContain(sendStep, answer, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains(sendStep, NextAction(answer), StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// A Held Case's hold is the Audit view's step only: the Inspection view
    /// states the Inspection report's own step, unsent, as for any other
    /// state.
    /// </summary>
    [Fact]
    public async Task AHeldCasesInspectionViewStatesTheInspectionReportsStep()
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.Held,
            SummaryCaseType = CaseType.Inspection,
            AssignedEngineerId = Guid.NewGuid(),
            HoldReason = "Awaiting the claimant"
        };
        store.GiveAudit(InspectionSentAtUtc, inspectionSent: false);
        var reports = new ReportsPerWork(store.CaseId) { Inspection = null };
        using var host = new ReadingHost(store, services =>
        {
            Substitute<ICaseReportGenerationStore>(services, reports);
            Substitute<ICaseReportSendHistoryQueries>(services, new SendsPerWork());
            Substitute<ICaseReportSnapshotSource>(
                services,
                new AssessmentReportDraftWebTests.FakeProjectionSource(AssessmentReportDraftWebTests.ReadyInput(store.CaseId)));
        });
        var inspectionPath = $"/Cases/{store.CaseId:D}?view=inspection";

        // No Inspection generation yet: Generate report, not the hold.
        var next = NextAction(await host.ReadAsync(inspectionPath));
        Assert.Contains($"<strong data-next-label>{CaseWorkspaceLabels.ReportDelivery.GenerateReport}</strong>", next, StringComparison.Ordinal);
        Assert.Contains("view=inspection#section-report", next, StringComparison.Ordinal);
        Assert.DoesNotContain("data-next-held", next, StringComparison.Ordinal);
        Assert.DoesNotContain("data-next-release-hold", next, StringComparison.Ordinal);

        // The Inspection report stored: its delivery is the step.
        reports.Inspection = ReportsPerWork.Generation(store.CaseId, Reference, CaseWorkKind.Primary);
        next = NextAction(await host.ReadAsync(inspectionPath));
        Assert.Contains($"<strong data-next-label>{CaseWorkspaceLabels.ReportDelivery.SendReport}</strong>", next, StringComparison.Ordinal);
        Assert.DoesNotContain("data-next-held", next, StringComparison.Ordinal);

        // The Audit view of the same Case keeps the hold.
        var auditNext = NextAction(await host.ReadAsync($"/Cases/{store.CaseId:D}"));
        Assert.Contains("data-next-held>", auditNext, StringComparison.Ordinal);
        Assert.Contains("data-next-hold-reason>Awaiting the claimant</small>", auditNext, StringComparison.Ordinal);
        Assert.Contains("data-next-release-hold", auditNext, StringComparison.Ordinal);
    }

    /// <summary>
    /// After the Inspection report is stored, the Principal's profile
    /// determines whether Create audit is suggested beside Send report.
    /// An unassigned Case must first be handed on. An accepted send
    /// leaves neither action as the next step.
    /// </summary>
    [Theory]
    [InlineData(CaseType.Inspection, true, true, CreateAuditPrompt.Always)]
    [InlineData(CaseType.Inspection, false, true, CreateAuditPrompt.Always)]
    [InlineData(CaseType.Inspection, false, true, CreateAuditPrompt.Never)]
    [InlineData(CaseType.Inspection, false, false, CreateAuditPrompt.Always)]
    public async Task CreateAuditBesideSendReportIsTheNextActionUntilTheInspectionReportIsSent(
        CaseType caseType, bool sent, bool engineerAssigned, CreateAuditPrompt prompt)
    {
        var store = new RecordingCaseDetailsStore
        {
            State = sent ? CaseLifecycleState.ReportSent : CaseLifecycleState.ReportPreparation,
            SummaryCaseType = caseType,
            CreateAuditPrompt = prompt,
            AssignedEngineerId = engineerAssigned ? Guid.NewGuid() : null,
            ReportSentEvidence = sent ? SentEvidence(InspectionSentAtUtc) : null
        };
        using var host = new ReadingHost(store, services =>
        {
            Substitute<ICaseReportGenerationStore>(services, new ReportsPerWork(store.CaseId));
            Substitute<ICaseReportSnapshotSource>(
                services,
                new AssessmentReportDraftWebTests.FakeProjectionSource(AssessmentReportDraftWebTests.ReadyInput(store.CaseId)));
        });

        var html = await host.ReadAsync($"/Cases/{store.CaseId:D}");

        if (sent)
        {
            AssertNoNextActionCard(html);
            return;
        }
        var next = NextAction(html);
        Assert.DoesNotContain("data-next-mark-completed", next, StringComparison.Ordinal);
        if (!engineerAssigned)
        {
            Assert.Contains(CaseWorkspaceLabels.AssignEngineer, next, StringComparison.Ordinal);
            Assert.DoesNotContain("data-next-create-audit", next, StringComparison.Ordinal);
            return;
        }
        if (prompt == CreateAuditPrompt.Never)
        {
            Assert.Contains(
                $"<strong data-next-label>{CaseWorkspaceLabels.ReportDelivery.SendReport}</strong>",
                next,
                StringComparison.Ordinal);
            Assert.DoesNotContain("data-next-create-audit", next, StringComparison.Ordinal);
            Assert.DoesNotContain("data-next-resolve-query", next, StringComparison.Ordinal);
            return;
        }
        // The step is Create audit's own control, not its words beside it
        // (operator, 8 October 2026), with Send report beside it; reading,
        // Send report jumps to the Report section.
        Assert.DoesNotContain("data-next-label", next, StringComparison.Ordinal);
        Assert.Contains("data-next-audit-or-send", next, StringComparison.Ordinal);
        var sendReport = Regex.Match(next, $"<a [^>]*data-next-send-report[^>]*>{CaseWorkspaceLabels.ReportDelivery.SendReport}</a>");
        Assert.True(sendReport.Success, "Send report is not drawn beside Create audit.");
        Assert.Contains("data-section-jump=\"report\"", sendReport.Value, StringComparison.Ordinal);
        Assert.Contains(
            $"<button type=\"button\" class=\"btn next-step-go\" data-dialog-open=\"case-create-audit-dialog\" data-next-create-audit>{Frame.CreateAudit}</button>",
            next,
            StringComparison.Ordinal);
        Assert.DoesNotContain("menu-gated", next, StringComparison.Ordinal);
    }

    /// <summary>
    /// Where the Case's Claim Source withholds the Audit, Create audit is not
    /// the Next action: Send report is, with one line naming the rule, and the
    /// Actions menu keeps Create audit greyed with the same sentence on hover.
    /// A rule that does not apply to this Case changes nothing.
    /// </summary>
    [Theory]
    [InlineData("never", ClaimSourceAuditReports.Never, false, "no audit on any Case")]
    [InlineData("total-loss", ClaimSourceAuditReports.NotOnTotalLoss, true, "no audit on Total loss")]
    [InlineData("not-total-loss", ClaimSourceAuditReports.NotOnTotalLoss, false, null)]
    public async Task ACaseWhoseClaimSourceWithholdsTheAuditSendsItsReportAndSaysWhy(
        string name, ClaimSourceAuditReports setting, bool totalLoss, string? rule)
    {
        Assert.NotEmpty(name);
        var limit = new CaseAuditLimit("Bracken Brokers", setting, totalLoss);
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportPreparation,
            SummaryCaseType = CaseType.Inspection,
            AssignedEngineerId = Guid.NewGuid(),
            CreateAuditPrompt = CreateAuditPrompt.Always,
            AuditLimit = limit
        };
        using var host = new ReadingHost(store, services =>
        {
            Substitute<ICaseReportGenerationStore>(services, new ReportsPerWork(store.CaseId));
            Substitute<ICaseReportSnapshotSource>(
                services,
                new AssessmentReportDraftWebTests.FakeProjectionSource(AssessmentReportDraftWebTests.ReadyInput(store.CaseId)));
        });

        var html = WebUtility.HtmlDecode(await host.ReadAsync($"/Cases/{store.CaseId:D}"));

        var next = NextAction(html);
        if (rule is null)
        {
            Assert.Contains("data-next-create-audit", next, StringComparison.Ordinal);
            Assert.DoesNotContain("data-next-audit-limit", html, StringComparison.Ordinal);
            Assert.DoesNotContain("data-create-audit-condition", html, StringComparison.Ordinal);
            return;
        }

        var sentence = $"Audit not produced — Bracken Brokers rule ({rule}).";
        Assert.Equal(sentence, limit.Notice);
        Assert.DoesNotContain("data-next-create-audit", next, StringComparison.Ordinal);
        Assert.Contains($"<strong data-next-label>{CaseWorkspaceLabels.ReportDelivery.SendReport}</strong>", next, StringComparison.Ordinal);
        Assert.Contains($"<small data-next-audit-limit>{sentence}</small>", next, StringComparison.Ordinal);
        Assert.Contains($"title=\"{sentence}\" data-create-audit-condition=\"{sentence}\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-dialog-open=\"case-create-audit-dialog\"", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// A Report sent Case with an open query answers it next, before Create
    /// audit (operator, 27 October 2026): a query that came by e-mail leads to
    /// that message's reply with Mark query done ticked, while staff mail is
    /// available; otherwise, and for a staff-logged query, the step is Mark
    /// done. The ribbon's chip reads Query.
    /// </summary>
    [Theory]
    [InlineData(CaseQuerySource.Mail, true, CaseType.Inspection)]
    [InlineData(CaseQuerySource.Mail, false, CaseType.Inspection)]
    [InlineData(CaseQuerySource.Staff, true, CaseType.Inspection)]
    public async Task ResolveQueryIsTheNextActionOfAReportSentCaseWithAnOpenQuery(
        CaseQuerySource source, bool staffMail, CaseType caseType)
    {
        var messageId = Guid.NewGuid();
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportSent,
            SummaryCaseType = caseType,
            AssignedEngineerId = Guid.NewGuid(),
            ReportSentEvidence = SentEvidence(InspectionSentAtUtc),
            HasOpenQuery = true,
            OldestOpenQuery = new(Guid.NewGuid(), source, source == CaseQuerySource.Mail ? messageId : null)
        };
        using var host = new ReadingHost(store, services =>
        {
            Substitute<ICaseReportGenerationStore>(services, new ReportsPerWork(store.CaseId));
            Substitute<ICaseReportSnapshotSource>(
                services,
                new AssessmentReportDraftWebTests.FakeProjectionSource(AssessmentReportDraftWebTests.ReadyInput(store.CaseId)));
            if (staffMail)
            {
                Substitute<IStaffMailSend>(services, new OfferedStaffMailSend());
            }
        });

        var html = await host.ReadAsync($"/Cases/{store.CaseId:D}");
        var next = NextAction(html);

        Assert.Contains("data-next-answer-query", next, StringComparison.Ordinal);
        Assert.DoesNotContain("data-next-create-audit", next, StringComparison.Ordinal);
        Assert.DoesNotContain("data-next-mark-completed", next, StringComparison.Ordinal);
        Assert.Contains($">{OperatorLabels.QueryStage}</span>", RibbonStateChip(html), StringComparison.Ordinal);
        if (source == CaseQuerySource.Mail && staffMail)
        {
            Assert.Contains($"<strong data-next-label>{Frame.AnswerQuery}</strong>", next, StringComparison.Ordinal);
            var reply = Regex.Match(next, "<a[^>]*data-next-reply-query[^>]*>");
            Assert.True(reply.Success, "The Next action does not lead to the query's reply.");
            Assert.Contains($"href=\"/Inbox?open={messageId:D}", reply.Value, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("compose=reply", reply.Value, StringComparison.Ordinal);
            Assert.Contains($"correspondenceCaseReference={Reference}", reply.Value, StringComparison.Ordinal);
            Assert.Contains("markQueryDone=true", reply.Value, StringComparison.Ordinal);
            Assert.DoesNotContain("handler=MarkQueryDone", next, StringComparison.OrdinalIgnoreCase);
            return;
        }
        Assert.DoesNotContain("data-next-reply-query", next, StringComparison.Ordinal);
        Assert.Contains("handler=MarkQueryDone", next, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(CaseWorkspaceLabels.Queries.MarkDone, next, StringComparison.Ordinal);
        Assert.Contains(Frame.AnswerQuery, next, StringComparison.Ordinal);
    }

    /// <summary>
    /// A Report sent Case with no open query reads Report sent and has no
    /// query step (operator, 11 October 2026).
    /// </summary>
    [Fact]
    public async Task AReportSentCaseWithoutAnOpenQueryReadsReportSentAndHasNoQueryStep()
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportSent,
            AssignedEngineerId = Guid.NewGuid(),
            ReportSentEvidence = SentEvidence(InspectionSentAtUtc)
        };
        using var host = new ReadingHost(store, services =>
        {
            Substitute<ICaseReportGenerationStore>(services, new ReportsPerWork(store.CaseId));
            Substitute<ICaseReportSnapshotSource>(
                services,
                new AssessmentReportDraftWebTests.FakeProjectionSource(AssessmentReportDraftWebTests.ReadyInput(store.CaseId)));
        });

        var html = await host.ReadAsync($"/Cases/{store.CaseId:D}");

        AssertNoNextActionCard(html);
        Assert.Contains($">{OperatorLabels.CaseStage(CaseLifecycleState.ReportSent)}</span>", RibbonStateChip(html), StringComparison.Ordinal);
    }

    /// <summary>
    /// Once Report sent is recorded, the Case's open tasks are the Next
    /// action, oldest first, each a jump to Tasks (operator, 6 October 2026);
    /// no line is drawn above them.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenTasksAreListedInTheNextActionOnceTheReportIsSent(bool declaredSend)
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportSent,
            SummaryCaseType = CaseType.Inspection,
            AssignedEngineerId = Guid.NewGuid(),
            ReportSentEvidence = declaredSend ? null : SentEvidence(InspectionSentAtUtc)
        };
        if (declaredSend)
        {
            store.Works = DeclaredSendWork(store.CaseId, InspectionSentAtUtc);
        }
        Pegasus.Core.Tasks.CaseOpenTask[] openTasks =
        [
            new(Guid.NewGuid(), "Send the invoice to the Principal"),
            new(Guid.NewGuid(), "Phone the claimant")
        ];
        using var host = new ReadingHost(store, services =>
        {
            Substitute<ICaseReportGenerationStore>(services, new ReportsPerWork(store.CaseId));
            Substitute<ICaseReportSnapshotSource>(
                services,
                new AssessmentReportDraftWebTests.FakeProjectionSource(AssessmentReportDraftWebTests.ReadyInput(store.CaseId)));
            Substitute<IGetCasePageFrame>(services, new PageFrameWithOpenTasks(store, openTasks));
        });

        var html = await host.ReadAsync($"/Cases/{store.CaseId:D}");

        var next = NextAction(html);
        var reportSentCell = ReportSentOverviewCell(html);
        Assert.Contains(declaredSend ? "WhatsApp" : "reports@collision.example", reportSentCell, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.OfficeTime(InspectionSentAtUtc), reportSentCell, StringComparison.Ordinal);
        var listStart = next.IndexOf("data-open-tasks>", StringComparison.Ordinal);
        Assert.True(listStart >= 0, "The Next action must list the open tasks.");
        var list = next[listStart..];
        Assert.True(
            list.IndexOf(openTasks[0].Description, StringComparison.Ordinal)
                < list.IndexOf(openTasks[1].Description, StringComparison.Ordinal),
            "The open tasks are listed oldest first.");
        foreach (var task in openTasks)
        {
            Assert.Contains($"data-open-task=\"{task.Id:D}\"", list, StringComparison.Ordinal);
            Assert.Contains(task.Description, list, StringComparison.Ordinal);
            // The row is the link: its description opens the dialog (v41 K3).
            Assert.Matches(
                $"<li class=\"blocker\" data-open-task=\"{task.Id:D}\">\\s*<a [^>]*data-dialog-open=\"case-tasks-dialog\"[^>]*><strong>{Regex.Escape(task.Description)}</strong></a>\\s*</li>",
                list);
        }
        // Each opens the Tasks dialog, with ?dialog=tasks drawing it open without script.
        Assert.Equal(openTasks.Length, Occurrences(list, "data-dialog-open=\"case-tasks-dialog\""));
        Assert.Contains("dialog=tasks", list, StringComparison.Ordinal);
        Assert.DoesNotContain("section-tasks", list, StringComparison.Ordinal);
    }

    /// <summary>
    /// A closed Case that still has an open task lists Archive greyed with the
    /// same sentence (operator, 6 October 2026).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenTasksGreyArchive(bool declaredSend)
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.PrincipalCancelled,
            ReportSentEvidence = declaredSend ? null : SentEvidence(InspectionSentAtUtc)
        };
        if (declaredSend)
        {
            store.Works = DeclaredSendWork(store.CaseId, InspectionSentAtUtc);
        }
        var condition = Pegasus.Core.Tasks.CaseTaskRules.OpenTasksBlockTerminal;
        using var host = new ReadingHost(store, services =>
            Substitute<IGetCasePageFrame>(
                services,
                new PageFrameWithOpenTasks(store, [new(Guid.NewGuid(), "Return the keys")])));

        var html = await host.ReadAsync($"/Cases/{store.CaseId:D}");
        var bar = RecordBar(html);

        Assert.Contains($"<span class=\"menu-gated\" title=\"{condition}\" data-open-tasks-condition=\"{condition}\">", bar, StringComparison.Ordinal);
        Assert.Contains("disabled aria-disabled=\"true\" data-archive-case>", bar, StringComparison.Ordinal);
        Assert.DoesNotContain("data-dialog-open=\"case-archive-dialog\"", bar, StringComparison.Ordinal);

        // The task remains, so the card is drawn, holding the task list.
        Assert.Contains("data-open-tasks>", NextAction(html), StringComparison.Ordinal);
    }

    /// <summary>
    /// A closed or archived Case with nothing left to do draws no Next action
    /// card, not one reading None with a Notes link (operator, 19 October
    /// 2026).
    /// </summary>
    [Theory]
    [InlineData(CaseLifecycleState.PrincipalCancelled, false)]
    [InlineData(CaseLifecycleState.CollisionEngineersRejected, false)]
    [InlineData(CaseLifecycleState.CreatedInError, false)]
    [InlineData(CaseLifecycleState.SourceEmailUnlinked, false)]
    [InlineData(CaseLifecycleState.ReportSent, true)]
    public async Task AClosedOrArchivedCaseDrawsNoNextActionCard(CaseLifecycleState state, bool archived)
    {
        var store = new RecordingCaseDetailsStore
        {
            State = state,
            ReportSentEvidence = SentEvidence(InspectionSentAtUtc),
            Archive = archived
                ? new(InspectionSentAtUtc, ActionActor.SystemWorker("archiver"), "Archived for this test")
                : null
        };
        using var host = new ReadingHost(store);

        var html = await host.ReadAsync($"/Cases/{store.CaseId:D}");

        AssertNoNextActionCard(html);
    }

    /// <summary>
    /// Generate report posted from the Inspection view makes the Inspection
    /// report, lands back on the Inspection view with that report marked to
    /// open once, and the Next action there moves on to its delivery
    /// (operator, 2 October 2026).
    /// </summary>
    [Fact]
    public async Task GenerateReportFromTheInspectionViewReturnsToItWithTheReportToOpen()
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportPreparation,
            SummaryCaseType = CaseType.Inspection,
            AssignedEngineerId = Guid.NewGuid()
        };
        store.GiveAudit(InspectionSentAtUtc, inspectionSent: false);
        var reports = new ReportsPerWork(store.CaseId) { Inspection = null };
        var generator = new InspectionReportGenerator(reports, store.CaseId);
        using var workspace = await EnterEngineerEditModeAsync(store, services =>
        {
            Substitute<IGetCaseHeader>(services, store);
            Substitute<ICaseReportGenerationStore>(services, reports);
            Substitute<IGenerateCaseReport>(services, generator);
            Substitute<ICaseReportSnapshotSource>(
                services,
                new AssessmentReportDraftWebTests.FakeProjectionSource(AssessmentReportDraftWebTests.ReadyInput(store.CaseId)));
        }, keepDatabase: true);
        var caseId = store.CaseId.ToString("D");

        using var generated = await workspace.Client.PostAsync(
            $"/Cases/{caseId}?handler=GenerateReport&section=report",
            Form(
                workspace.AntiforgeryToken,
                ("id", caseId),
                ("operationKey", Guid.NewGuid().ToString("N")),
                ("editLeaseToken", store.LeaseToken),
                ("expectedCaseVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("view", "inspection")));

        Assert.Equal(HttpStatusCode.Redirect, generated.StatusCode);
        Assert.Equal($"/Cases/{caseId}?section=report&view=inspection", generated.Headers.Location?.OriginalString);
        Assert.Equal(CaseWorkSelector.Primary, Assert.Single(generator.Requests).Work);

        var arrived = WebUtility.HtmlDecode(await GetHtmlAsync(workspace.Client, generated.Headers.Location!.OriginalString));
        var report = Section(arrived, "section-report-title");
        Assert.Matches(
            "<a[^>]*data-report-artifact=\"AssessmentReport\"[^>]*data-open-on-arrival=\"true\"",
            report);
        Assert.Contains($"generationId={reports.Inspection!.Id:D}", report, StringComparison.Ordinal);
        Assert.Contains("view=inspection", report, StringComparison.Ordinal);
        var next = NextAction(arrived);
        Assert.Contains($"<strong data-next-label>{CaseWorkspaceLabels.ReportDelivery.SendReport}</strong>", next, StringComparison.Ordinal);

        var later = WebUtility.HtmlDecode(await GetHtmlAsync(workspace.Client, $"/Cases/{caseId}?section=report&view=inspection"));
        Assert.DoesNotContain("data-open-on-arrival=\"true\"", later, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GenerateFromTheInspectionViewRetriesTheAuditReplacementKeys(bool failedCompanion)
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportPreparation, SummaryCaseType = CaseType.Inspection,
            AssignedEngineerId = Guid.NewGuid()
        };
        store.GiveAudit(InspectionSentAtUtc, inspectionSent: false);
        var reports = new ReportsPerWork(store.CaseId);
        var generation = reports.Inspection!;
        var auditId = Guid.NewGuid();
        var reportKey = AuditReplacementKeys.For(auditId, CaseReportArtifactKind.AssessmentReport);
        var feeKey = AuditReplacementKeys.For(auditId, CaseReportArtifactKind.FeeNote);
        var report = generation.Artifacts[0] with { OperationKey = reportKey };
        if (!failedCompanion)
            report = report with { Status = CaseReportArtifactStatus.Failed, VersionId = null, Sha256 = null };
        var fee = report with { Id = Guid.NewGuid(), Kind = CaseReportArtifactKind.FeeNote,
            Status = CaseReportArtifactStatus.Failed, OperationKey = feeKey, VersionId = null, Sha256 = null };
        reports.Inspection = generation with { Artifacts = failedCompanion ? [report, fee] : [report] };
        var generator = new RecordingReportCommands();
        using var workspace = await EnterEngineerEditModeAsync(store, services =>
        {
            Substitute<IGetCaseHeader>(services, store);
            Substitute<ICaseReportGenerationStore>(services, reports);
            Substitute<IGenerateCaseReport>(services, generator);
            Substitute<ICaseReportSnapshotSource>(services,
                new AssessmentReportDraftWebTests.FakeProjectionSource(AssessmentReportDraftWebTests.ReadyInput(store.CaseId)));
        }, keepDatabase: true);
        var caseId = store.CaseId.ToString("D");
        var html = await GetHtmlAsync(workspace.Client, $"/Cases/{caseId}?section=report&view=inspection");
        var form = Regex.Match(html, "<form[^>]*id=\"case-generate-report-form\"[\\s\\S]*?</form>").Value;
        Assert.NotEmpty(form);
        static string Input(string content, string name) =>
            Regex.Match(content, $"name=\"{name}\" value=\"([^\"]+)\"").Groups[1].Value;
        var postedReportKey = Input(form, "operationKey");
        var postedFeeKey = Input(form, "feeNoteOperationKey");
        Assert.Equal(reportKey, postedReportKey);
        if (failedCompanion) Assert.Equal(feeKey, postedFeeKey);
        using var response = await workspace.Client.PostAsync($"/Cases/{caseId}?handler=GenerateReport&section=report",
            Form(workspace.AntiforgeryToken, ("id", caseId), ("operationKey", postedReportKey),
                ("feeNoteOperationKey", postedFeeKey), ("editLeaseToken", store.LeaseToken),
                ("expectedCaseVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)), ("view", "inspection")));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var request = Assert.IsType<GenerateCaseReportRequest>(Assert.Single(generator.Calls));
        Assert.Equal(CaseWorkSelector.Primary, request.Work);
        Assert.Equal(reportKey, request.OperationKey);
        if (failedCompanion) Assert.Equal(feeKey, request.FeeNoteOperationKey);
    }

    /// <summary>
    /// While the Inspection report is not ready, the Inspection view's Next
    /// action is that report's own first blocker and its Report not ready
    /// card lists every one, each linking to its section in the Inspection
    /// view (operator, 2 October 2026; 8 October 2026).
    /// </summary>
    [Fact]
    public async Task TheInspectionViewListsTheInspectionReportsBlockers()
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportPreparation,
            SummaryCaseType = CaseType.Inspection,
            AssignedEngineerId = Guid.NewGuid()
        };
        store.GiveAudit(InspectionSentAtUtc, inspectionSent: false);
        using var host = new ReadingHost(store, services =>
        {
            Substitute<ICaseReportGenerationStore>(services, new ReportsPerWork(store.CaseId) { Inspection = null });
            Substitute<ICaseReportSnapshotSource>(services, store);
        });

        var html = await host.ReadAsync($"/Cases/{store.CaseId:D}?view=inspection");
        var next = NextAction(html);
        var card = ReportNotReadyRegex().Match(html);

        Assert.True(card.Success, "The Report not ready card is not rendered.");
        Assert.DoesNotContain("data-report-not-ready", next, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(next, "data-next-label"));
        Assert.Matches("(?s)data-next-step data-report-blocker=\"[a-z-]+\".*?href=\"[^\"]*view=inspection#section-", next);
        var blockerLinks = Regex.Matches(card.Value, "data-report-blocker=\"[a-z-]+\".*?href=\"([^\"]+)\"", RegexOptions.Singleline);
        Assert.NotEmpty(blockerLinks);
        Assert.All(blockerLinks, link => Assert.Contains("view=inspection#section-", link.Groups[1].Value, StringComparison.Ordinal));
    }

    /// <summary>
    /// The Inspection report already sent is generated and sent
    /// again from the Inspection view when needed (operator, 2 October 2026):
    /// each command posted from it reaches the report use cases on the
    /// Inspection's own work and lands back on the Inspection view's Report.
    /// </summary>
    [Fact]
    public async Task TheInspectionReportIsGeneratedAndSentAgainFromTheInspectionView()
    {
        var store = AuditedCase();
        var commands = new RecordingReportCommands();
        using var workspace = await EnterEngineerEditModeAsync(store, services =>
        {
            Substitute<ICaseReportGenerationStore>(services, new ReportsPerWork(store.CaseId));
            Substitute<IGenerateCaseReport>(services, commands);
            Substitute<ISendCaseReport>(services, commands);
        }, keepDatabase: true);
        var caseId = store.CaseId.ToString("D");
        var version = store.CaseVersion.ToString(CultureInfo.InvariantCulture);

        async Task PostFromTheInspectionViewAsync(string handler, string? dialog, params (string Name, string Value)[] fields)
        {
            using var posted = await workspace.Client.PostAsync(
                $"/Cases/{caseId}?handler={handler}&section=report",
                Form(workspace.AntiforgeryToken, [("id", caseId), .. fields, ("view", "inspection")]));

            Assert.Equal(HttpStatusCode.Redirect, posted.StatusCode);
            Assert.Equal(
                $"/Cases/{caseId}?section=report&view=inspection{(dialog is null ? string.Empty : $"&dialog={dialog}")}",
                posted.Headers.Location?.OriginalString);
        }

        await PostFromTheInspectionViewAsync(
            "GenerateReport",
            dialog: null,
            ("operationKey", Guid.NewGuid().ToString("N")),
            ("editLeaseToken", store.LeaseToken),
            ("expectedCaseVersion", version));
        // The recording fake refuses the send once it has the request, and a
        // refused send lands back with the Send report dialog reopened on its
        // notice (v48 item N), still on the Inspection view's Report.
        await PostFromTheInspectionViewAsync(
            "SendReport",
            dialog: "send-report",
            ("operationKey", Guid.NewGuid().ToString("N")),
            ("editLeaseToken", store.LeaseToken),
            ("expectedCaseVersion", version),
            ("generationId", Guid.NewGuid().ToString("D")),
            ("expectedGenerationVersion", "1"),
            ("coveringMessage", "Please find attached our report."),
            ("toRecipients", "handler@principal.example"));

        Assert.Equal(2, commands.Calls.Count);
        Assert.Equal(CaseWorkSelector.Primary, Assert.IsType<GenerateCaseReportRequest>(commands.Calls[0]).Work);
        Assert.Equal(CaseWorkSelector.Primary, Assert.IsType<SendCaseReportRequest>(commands.Calls[1]).Work);
    }

    /// <summary>A PCH standalone Audit Case with its second Audit: With Engineer on that Audit.</summary>
    private static RecordingCaseDetailsStore PairedStandaloneAudit()
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportPreparation,
            SummaryCaseType = CaseType.Audit,
            PrincipalCode = "PCH",
            CaseReference = "a.PCH3100042"
        };
        store.GiveAudit(InspectionSentAtUtc);
        return store;
    }

    /// <summary>
    /// A standalone Audit Case's two views are both Audits, each named by its
    /// reference; both draw the Original report box on the first Audit's
    /// report.
    /// </summary>
    [Fact]
    public async Task AStandaloneAuditWithItsSecondAuditHasTwoAuditViews()
    {
        var store = PairedStandaloneAudit();
        using var host = new ReadingHost(store);

        var current = await host.ReadAsync($"/Cases/{store.CaseId:D}");

        var card = ViewsCard(current);
        Assert.Contains(
            $"<a href=\"/Cases/{store.CaseId:D}?view=primary\">{Frame.AuditView} · a.PCH3100042</a>",
            ViewRow(card, "primary"),
            StringComparison.Ordinal);
        Assert.Contains(
            $"<span aria-current=\"page\">{Frame.AuditView} · ap.PCH3100042</span>",
            ViewRow(card, "audit"),
            StringComparison.Ordinal);
        Assert.DoesNotContain($"{Frame.InspectionView} · ", card, StringComparison.Ordinal);
        Assert.Contains("data-original-report-shown=\"ours\"", current, StringComparison.Ordinal);

        var primary = await host.ReadAsync($"/Cases/{store.CaseId:D}?view=primary");

        Assert.Contains(
            $"<span aria-current=\"page\">{Frame.AuditView} · a.PCH3100042</span>",
            ViewRow(ViewsCard(primary), "primary"),
            StringComparison.Ordinal);
        Assert.Contains(
            $"<span aria-current=\"true\" tabindex=\"-1\">{Frame.AuditView} · a.PCH3100042</span>",
            OriginalReportBox(primary),
            StringComparison.Ordinal);
        Assert.Equal(CaseWorkSelector.Primary, store.PageFrameQueries[^1].Work);
    }

    [Theory]
    [InlineData(CaseType.Audit, "inspection")]
    [InlineData(CaseType.Inspection, "primary")]
    public async Task AReadNamingTheOtherTypesViewOpensTheDefaultView(CaseType caseType, string view)
    {
        var store = new RecordingCaseDetailsStore { SummaryCaseType = caseType };
        store.GiveAudit(InspectionSentAtUtc);
        using var host = new ReadingHost(store, services =>
            Substitute<IGetCaseKind>(services, new FixedCaseKind(caseType)));

        using var response = await host.Client.GetAsync($"/Cases/{store.CaseId:D}?section=report&view={view}");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal($"/Cases/{store.CaseId:D}?section=report", response.Headers.Location?.OriginalString);
        Assert.Empty(store.PageFrameQueries);
    }

    [Fact]
    public async Task APostNamingTheInspectionViewOfAStandaloneAuditChangesNeitherWork()
    {
        var store = PairedStandaloneAudit();
        using var workspace = await EnterEditModeAsync(store, services =>
        {
            Substitute<IUnlinkReportEvidence>(services, store);
            Substitute<IGetCaseKind>(services, new FixedCaseKind(CaseType.Audit));
        });

        using var refused = await workspace.PostAsync(
            "Tasks?handler=UnlinkReportEvidence",
            workspace.MutationForm(
                "link-evidence",
                "Report sent",
                ("evidenceId", Guid.NewGuid().ToString("D")),
                ("declarationId", Guid.NewGuid().ToString("D")),
                ("view", "inspection")));

        Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        Assert.Empty(store.EvidenceUnlinks);

        using var linked = await workspace.PostAsync(
            "Tasks?handler=UnlinkReportEvidence",
            workspace.MutationForm(
                "link-evidence",
                "Report sent",
                ("evidenceId", Guid.NewGuid().ToString("D")),
                ("declarationId", Guid.NewGuid().ToString("D")),
                ("view", "primary")));

        Assert.Equal(HttpStatusCode.Redirect, linked.StatusCode);
        Assert.Equal(CaseWorkSelector.Primary, Assert.Single(store.EvidenceUnlinks).Work);
    }

    /// <summary>
    /// An unpaired standalone Audit in the original engineer report workflow
    /// uses the same Total loss test as an Inspection with that prompt, and
    /// never takes the step on Never. A Claim Source can withhold the Audit. Once a send is
    /// accepted, Next action leaves Create audit behind.
    /// </summary>
    [Theory]
    [InlineData("audit-orig-tl", CaseType.Audit, CreateAuditPrompt.OnTotalLoss, "total_loss", null, false, true)]
    [InlineData("audit-ce-tl", CaseType.Audit, CreateAuditPrompt.OnTotalLoss, null, "total_loss", false, true)]
    [InlineData("audit-claim-source-never", CaseType.Audit, CreateAuditPrompt.OnTotalLoss, "total_loss", null, true, false)]
    [InlineData("audit-repairable", CaseType.Audit, CreateAuditPrompt.OnTotalLoss, "repairable", null, false, false)]
    [InlineData("audit-never-tl", CaseType.Audit, CreateAuditPrompt.Never, "total_loss", "total_loss", false, false)]
    [InlineData("inspection-repairable", CaseType.Inspection, CreateAuditPrompt.OnTotalLoss, null, "repairable", false, false)]
    [InlineData("inspection-tl", CaseType.Inspection, CreateAuditPrompt.OnTotalLoss, null, "total_loss", false, true)]
    public async Task TheNextActionOffersCreateAuditBesideSendReportWhereTheCasesPromptAsksForIt(
        string scenario,
        CaseType caseType,
        CreateAuditPrompt prompt,
        string? originalOutcome,
        string? outcome,
        bool claimSourceNever,
        bool expectsAuditStep)
    {
        Assert.NotEmpty(scenario);
        async Task<string> ReadAsync(bool sentEvidence, bool acceptedSend)
        {
            var store = new RecordingCaseDetailsStore
            {
                State = sentEvidence ? CaseLifecycleState.ReportSent : CaseLifecycleState.ReportPreparation,
                SummaryCaseType = caseType,
                AssignedEngineerId = Guid.NewGuid(),
                ReportSentEvidence = sentEvidence ? SentEvidence(InspectionSentAtUtc) : null,
                CreateAuditPrompt = prompt,
                AuditLimit = claimSourceNever
                    ? new CaseAuditLimit("Hastings Insurance", ClaimSourceAuditReports.Never, false)
                    : null,
                PrimaryOriginalReportOutcome = originalOutcome,
                PrimaryAssessmentOutcome = outcome
            };
            using var host = new ReadingHost(store, services =>
            {
                Substitute<ICaseReportGenerationStore>(services, new ReportsPerWork(store.CaseId));
                Substitute<ICaseReportSendHistoryQueries>(
                    services,
                    new SendsPerWork { Audit = acceptedSend ? 1 : 0 });
                Substitute<ICaseReportSnapshotSource>(
                    services,
                    new AssessmentReportDraftWebTests.FakeProjectionSource(AssessmentReportDraftWebTests.ReadyInput(store.CaseId)));
            });
            return await host.ReadAsync($"/Cases/{store.CaseId:D}");
        }

        var button =
            $"<button type=\"button\" class=\"btn next-step-go\" data-dialog-open=\"case-create-audit-dialog\" data-next-create-audit>{Frame.CreateAudit}</button>";

        var unsent = NextAction(await ReadAsync(sentEvidence: false, acceptedSend: false));

        if (claimSourceNever)
        {
            Assert.Contains("Hastings Insurance rule (no audit on any Case).", unsent, StringComparison.Ordinal);
        }
        if (expectsAuditStep)
        {
            Assert.DoesNotContain("data-next-label", unsent, StringComparison.Ordinal);
            Assert.Contains("data-next-audit-or-send", unsent, StringComparison.Ordinal);
            Assert.Equal(1, Regex.Count(unsent, "data-next-create-audit"));
            Assert.Contains(button, unsent, StringComparison.Ordinal);
            Assert.Contains("data-next-send-report", unsent, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains(
                $"<strong data-next-label>{CaseWorkspaceLabels.ReportDelivery.SendReport}</strong>",
                unsent,
                StringComparison.Ordinal);
            Assert.DoesNotContain("data-next-create-audit", unsent, StringComparison.Ordinal);
            Assert.DoesNotContain("data-next-audit-or-send", unsent, StringComparison.Ordinal);
        }

        // After Sent evidence is linked, and after an accepted send before Sent evidence is observed.
        AssertNoNextActionCard(await ReadAsync(sentEvidence: true, acceptedSend: false));
        AssertNoNextActionCard(await ReadAsync(sentEvidence: false, acceptedSend: true));
    }

    /// <summary>
    /// Before the first report is generated, a PCH total-loss standalone Audit
    /// never draws Create audit in Next action — whether a blocker stands, no
    /// generation exists or the generation is stale (operator, 7 December
    /// 2026). A report recorded on its way to Box is sendable, so Create audit
    /// is drawn with Send report beside it as for a stored one.
    /// </summary>
    [Theory]
    [InlineData("blocker")]
    [InlineData("no-report")]
    [InlineData("stale")]
    [InlineData("being-stored")]
    public async Task PchTotalLossStandaloneAuditShowsCreateAuditOnlyOnceItsFirstReportIsRecorded(string stage)
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportPreparation,
            SummaryCaseType = CaseType.Audit,
            PrincipalCode = "PCH",
            AssignedEngineerId = Guid.NewGuid(),
            CreateAuditPrompt = CreateAuditPrompt.OnTotalLoss,
            PrimaryOriginalReportOutcome = "total_loss"
        };
        var source = new AssessmentReportDraftWebTests.FakeProjectionSource(
            AssessmentReportDraftWebTests.ReadyInput(store.CaseId));
        if (stage == "blocker")
        {
            source.Readiness = source.Readiness with
            {
                Assessment = source.Readiness.Assessment with
                {
                    Fields =
                    [
                        .. source.Readiness.Assessment.Fields.Where(
                            field => field.Path != Pegasus.Core.Assessment.AssessmentVocabulary.DamageMarkers)
                    ]
                }
            };
        }
        var reports = new ReportsPerWork(store.CaseId);
        if (stage == "no-report")
        {
            reports.Audit = null;
        }
        else if (stage == "stale")
        {
            reports.Audit = reports.Audit! with { State = CaseReportGenerationState.Stale };
        }
        else if (stage == "being-stored")
        {
            var pendingArtifact = reports.Audit!.Artifacts[0] with { Status = CaseReportArtifactStatus.Pending };
            reports.Audit = reports.Audit with { Artifacts = [pendingArtifact] };
        }

        using var host = new ReadingHost(store, services =>
        {
            Substitute<ICaseReportGenerationStore>(services, reports);
            Substitute<ICaseReportSendHistoryQueries>(services, new SendsPerWork());
            Substitute<ICaseReportSnapshotSource>(services, source);
        });

        var next = NextAction(await host.ReadAsync($"/Cases/{store.CaseId:D}"));

        if (stage == "being-stored")
        {
            Assert.Contains("data-next-audit-or-send", next, StringComparison.Ordinal);
            Assert.Equal(1, Regex.Count(next, "data-next-create-audit"));
            Assert.Contains("data-next-send-report", next, StringComparison.Ordinal);
            return;
        }
        Assert.DoesNotContain("data-next-create-audit", next, StringComparison.Ordinal);
        Assert.DoesNotContain("data-next-audit-or-send", next, StringComparison.Ordinal);
        if (stage == "blocker")
        {
            Assert.Contains("data-report-blocker", next, StringComparison.Ordinal);
            Assert.Contains("<strong data-next-label>Damage markers</strong>", next, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains(
                $"<strong data-next-label>{CaseWorkspaceLabels.ReportDelivery.GenerateReport}</strong>",
                next,
                StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Direct <see cref="CaseNextAction.Of"/> checks for standalone Audits:
    /// a PCH total-loss standalone Audit takes Create audit once stored and
    /// unsent, leaves it after an accepted send (listing open tasks when any
    /// exist), and never bypasses garage-audit refusal.
    /// </summary>
    [Fact]
    public void CaseNextActionAuditStepMatchesQdosForPchStandaloneAuditAndProtectsRefusals()
    {
        var caseId = Guid.NewGuid();
        var stored = ReportsPerWork.Generation(caseId, AuditReference, CaseWorkKind.Primary);
        var workflow = new CaseWorkflowRecord(
            caseId, new CaseIdentity(caseId, "PCH", 2031, 1, "a.PCH31001"), CaseLifecycleState.ReportPreparation,
            Guid.NewGuid(), null, null, null, null, null, null, 1)
        {
            CaseType = CaseType.Audit,
            AuditWorkflow = AuditWorkflowKind.OriginalEngineerReport
        };

        var auditStep = CaseNextAction.Of(
            workflow, CaseType.Audit, null, null, [], _ => null, stored, reportSent: false, takesAuditStep: true);
        Assert.NotNull(auditStep);
        Assert.True(auditStep.OpensCreateAudit);
        Assert.Equal(Frame.CreateAudit, auditStep.Label);

        var sendOnly = CaseNextAction.Of(
            workflow, CaseType.Audit, null, null, [], _ => null, stored, reportSent: false, takesAuditStep: false);
        Assert.NotNull(sendOnly);
        Assert.False(sendOnly.OpensCreateAudit);
        Assert.Equal(CaseWorkspaceLabels.ReportDelivery.SendReport, sendOnly.Label);

        Assert.Null(CaseNextAction.Of(
            workflow, CaseType.Audit, null, null, [], _ => null, stored, reportSent: true, hasOpenTasks: false, takesAuditStep: true));
        var openTasks = CaseNextAction.Of(
            workflow, CaseType.Audit, null, null, [], _ => null, stored, reportSent: true, hasOpenTasks: true, takesAuditStep: true);
        Assert.NotNull(openTasks);
        Assert.True(openTasks.ListsOpenTasks);

        var garageWorkflow = workflow with { AuditWorkflow = AuditWorkflowKind.GarageAuthorisationAndInvoice };
        var garageStep = CaseNextAction.Of(
            garageWorkflow, CaseType.Audit, null, null, [], _ => null, stored, reportSent: false, takesAuditStep: true);
        Assert.NotNull(garageStep);
        Assert.False(garageStep.OpensCreateAudit);
        Assert.Equal(CaseWorkspaceLabels.ReportDelivery.SendReport, garageStep.Label);
    }

    [Fact]
    public void GenerateOffersCreateAuditOnlyWhenTheGridChangesItAndTheAuditIsAllowed()
    {
        var caseId = Guid.NewGuid();
        var works = new CaseWorkSet(new CaseWork(caseId, caseId, CaseWorkKind.Primary, InspectionSentAtUtc), null);
        var workflow = new CaseWorkflowRecord(caseId, new CaseIdentity(caseId, "QDOS", 2031, 1, "QDOS31001"),
            CaseLifecycleState.ReportPreparation, Guid.NewGuid(), null, null, null, null, null, null, 1)
        { CaseType = CaseType.Inspection };
        CaseNextActionStep? Step(CaseWorkflowRecord current, CaseType type, CaseWorkSet set,
            bool changes, CaseAuditLimit? limit = null, bool finalSent = false) => CaseNextAction.Of(
                current, type, set, null, [], _ => null, null, false,
                auditLimit: limit, primaryCourtPartsChange: changes, finalReportSent: finalSent);

        Assert.True(Step(workflow, CaseType.Inspection, works, true)!.OffersCreateAudit);
        Assert.False(Step(workflow, CaseType.Inspection, works, false)!.OffersCreateAudit);
        Assert.False(Step(workflow, CaseType.Inspection, works, true,
            new CaseAuditLimit("Hastings", ClaimSourceAuditReports.Never, true))!.OffersCreateAudit);
        var auditWorkflow = workflow with { CaseType = CaseType.Audit, AuditWorkflow = AuditWorkflowKind.OriginalEngineerReport };
        Assert.True(Step(auditWorkflow, CaseType.Audit, works, true)!.OffersCreateAudit);
        var garage = auditWorkflow with { AuditWorkflow = AuditWorkflowKind.GarageAuthorisationAndInvoice };
        Assert.False(Step(garage, CaseType.Audit, works, true)!.OffersCreateAudit);
        Assert.True(Step(garage, CaseType.Audit, works, true, finalSent: true)!.OffersCreateAudit);
        Assert.False(Step(workflow, CaseType.Inspection, works with
        { Audit = new CaseWork(Guid.NewGuid(), caseId, CaseWorkKind.Audit, InspectionSentAtUtc) }, true)!.OffersCreateAudit);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GenerateDrawsTheEarlyAuditControlWhenTheGridChangesThePrimary(bool colleague)
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportPreparation, SummaryCaseType = CaseType.Inspection,
            AssignedEngineerId = Guid.NewGuid(), PrimaryCourtPartsChange = true,
            LeaseHolder = colleague ? Guid.NewGuid().ToString("D") : null
        };
        store.Works = new(new CaseWork(store.CaseId, store.CaseId, CaseWorkKind.Primary, InspectionSentAtUtc), null);
        var reports = new ReportsPerWork(store.CaseId) { Audit = null };
        using var host = new ReadingHost(store, services =>
        {
            Substitute<ICaseReportGenerationStore>(services, reports);
            Substitute<ICaseReportSnapshotSource>(services,
                new AssessmentReportDraftWebTests.FakeProjectionSource(AssessmentReportDraftWebTests.ReadyInput(store.CaseId)));
        });
        var next = NextAction(await host.ReadAsync($"/Cases/{store.CaseId:D}"));
        Assert.Contains("data-next-create-audit", next, StringComparison.Ordinal);
        Assert.Contains("data-section-jump=\"report\"", next, StringComparison.Ordinal);
        if (colleague) Assert.Contains("disabled", next, StringComparison.Ordinal);
        else Assert.Contains("data-dialog-open=\"case-create-audit-dialog\"", next, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheCreateAuditDialogNamesOnlyAnUnsentReplacement(bool anySend)
    {
        var grid = CourtPartsOmissions.Starting with { Repairable = ReportCourtParts.StatementPage };
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportPreparation, SummaryCaseType = CaseType.Inspection,
            AssignedEngineerId = Guid.NewGuid(), PrimaryCourtPartsOmissions = grid, PrimaryCourtPartsChange = true,
            AcceptWorkspaceSaves = true
        };
        store.Works = new(new CaseWork(store.CaseId, store.CaseId, CaseWorkKind.Primary, InspectionSentAtUtc), null);
        var reports = new ReportsPerWork(store.CaseId)
        {
            Audit = ReportsPerWork.Generation(store.CaseId, Reference, CaseWorkKind.Primary)
        };
        using var workspace = await EnterEngineerEditModeAsync(store, services =>
        {
            Substitute<ISaveCaseWorkspace>(services, store);
            Substitute<ICaseReportGenerationStore>(services, reports);
            Substitute<ICaseReportSendHistoryQueries>(services, new SendsPerWork { AnySent = anySend });
            Substitute<ICaseReportSnapshotSource>(services,
                new AssessmentReportDraftWebTests.FakeProjectionSource(AssessmentReportDraftWebTests.ReadyInput(store.CaseId)));
        }, keepDatabase: true);
        void AssertDialog(string html)
        {
            var confirmed = $"name=\"confirmedReplacement\" value=\"{reports.Audit!.Id:D}\"";
            if (anySend)
            {
                Assert.DoesNotContain(Frame.ReplacesUnsentReport, html, StringComparison.Ordinal);
                Assert.DoesNotContain(confirmed, html, StringComparison.Ordinal);
            }
            else
            {
                Assert.Contains(Frame.ReplacesUnsentReport, html, StringComparison.Ordinal);
                Assert.Contains(confirmed, html, StringComparison.Ordinal);
            }
            // The report stands, so Create audit is beside Send, not Generate, and opens the Audit.
            Assert.DoesNotContain("data-lands-on-first-report", html, StringComparison.Ordinal);
        }
        AssertDialog(await workspace.GetWorkspaceAsync());
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/Cases/{store.CaseId:D}?handler=Save")
        {
            Content = workspace.MutationForm(Guid.NewGuid().ToString("N"), "Claim corrected",
                ("claimantName", "Updated claimant"), ("section", "claim"))
        };
        request.Headers.Add("X-Requested-With", "fetch");
        request.Headers.Accept.ParseAdd("text/html");
        using var response = await workspace.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertDialog(await response.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// Undo audit names the unsent first report it makes again, on the page
    /// and on a save's redrawn dialogs, though the Audit has no report yet.
    /// </summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task TheUndoAuditDialogNamesOnlyAnUnsentReportThatLeftPartsOut(bool anySend, bool omitted)
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportPreparation, SummaryCaseType = CaseType.Inspection,
            AssignedEngineerId = Guid.NewGuid(), AcceptWorkspaceSaves = true
        };
        store.GiveAudit(InspectionSentAtUtc);
        var first = ReportsPerWork.Generation(store.CaseId, Reference, CaseWorkKind.Primary);
        var reports = new ReportsPerWork(store.CaseId)
        {
            Audit = null,
            Inspection = first with
            {
                Snapshot = first.Snapshot with
                {
                    Report = first.Snapshot.Report with
                    {
                        OmittedCourtParts = omitted ? ReportCourtParts.StatementPage : ReportCourtParts.None
                    }
                }
            }
        };
        using var workspace = await EnterEngineerEditModeAsync(store, services =>
        {
            Substitute<ISaveCaseWorkspace>(services, store);
            Substitute<ICaseReportGenerationStore>(services, reports);
            Substitute<ICaseReportSendHistoryQueries>(services, new SendsPerWork { AnySent = anySend });
            Substitute<ICaseReportSnapshotSource>(services,
                new AssessmentReportDraftWebTests.FakeProjectionSource(AssessmentReportDraftWebTests.ReadyInput(store.CaseId)));
        }, keepDatabase: true);
        void AssertDialog(string html)
        {
            Assert.Contains("case-undo-audit-dialog_reason", html, StringComparison.Ordinal);
            var confirmed = $"name=\"confirmedReplacement\" value=\"{first.Id:D}\"";
            if (anySend || !omitted)
            {
                Assert.DoesNotContain(Frame.ReplacesUnsentReport, html, StringComparison.Ordinal);
                Assert.DoesNotContain(confirmed, html, StringComparison.Ordinal);
            }
            else
            {
                Assert.Contains(Frame.ReplacesUnsentReport, html, StringComparison.Ordinal);
                Assert.Contains(confirmed, html, StringComparison.Ordinal);
            }
        }
        AssertDialog(await workspace.GetWorkspaceAsync());
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/Cases/{store.CaseId:D}?handler=Save")
        {
            Content = workspace.MutationForm(Guid.NewGuid().ToString("N"), "Claim corrected",
                ("claimantName", "Updated claimant"), ("section", "claim"))
        };
        request.Headers.Add("X-Requested-With", "fetch");
        request.Headers.Accept.ParseAdd("text/html");
        using var response = await workspace.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertDialog(await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData(CaseType.Inspection, true, true, "none", "inspection")]
    [InlineData(CaseType.Audit, true, true, "none", "primary")]
    [InlineData(CaseType.Inspection, false, true, "none", null)]
    [InlineData(CaseType.Inspection, true, false, "none", null)]
    [InlineData(CaseType.Inspection, true, true, "sent-then-stale", "inspection")]
    [InlineData(CaseType.Inspection, true, true, "sent", null)]
    public async Task TheCreateAuditDialogReturnsToTheFirstReportOnlyWhileTheOfferShows(
        CaseType caseType, bool gridChanges, bool ready, string report, string? view)
    {
        var store = FirstReportCase(caseType, gridChanges);
        var reports = new ReportsPerWork(store.CaseId) { Inspection = null };
        reports.Audit = report switch
        {
            "none" => null,
            "sent-then-stale" => reports.Audit! with { State = CaseReportGenerationState.Stale },
            _ => reports.Audit
        };
        var source = new AssessmentReportDraftWebTests.FakeProjectionSource(
            AssessmentReportDraftWebTests.ReadyInput(store.CaseId));
        if (!ready) source.Readiness = source.Readiness with { EligibleSignOffEngineers = [] };
        var sent = report != "none";
        using var host = new ReadingHost(store, services =>
        {
            Substitute<ICaseReportGenerationStore>(services, reports);
            Substitute<ICaseReportSendHistoryQueries>(services, new SendsPerWork { Audit = sent ? 1 : 0, AnySent = sent });
            Substitute<ICaseReportSnapshotSource>(services, source);
        });

        var html = await host.ReadAsync($"/Cases/{store.CaseId:D}");

        Assert.Equal(view is not null, html.Contains("data-next-create-audit", StringComparison.Ordinal));
        var dialog = Section(html, "case-create-audit-dialog-title");
        if (view is null)
        {
            Assert.DoesNotContain("name=\"view\"", dialog, StringComparison.Ordinal);
            Assert.DoesNotContain("name=\"section\"", dialog, StringComparison.Ordinal);
            Assert.DoesNotContain("data-lands-on-first-report", dialog, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains($"name=\"view\" value=\"{view}\" data-lands-on-first-report", dialog, StringComparison.Ordinal);
            Assert.Contains("name=\"section\" value=\"report\"", dialog, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// A save's answer that could not read the report readiness draws the
    /// dialog without it, so it cannot say the offer is showing.
    /// </summary>
    [Fact]
    public async Task ACreateAuditDialogDrawnWithoutReadinessNamesNoView()
    {
        var store = FirstReportCase(CaseType.Inspection, gridChanges: true);
        var source = new MovingSnapshotSource(new AssessmentReportDraftWebTests.FakeProjectionSource(
            AssessmentReportDraftWebTests.ReadyInput(store.CaseId)));
        using var workspace = await EnterEngineerEditModeAsync(store, services =>
        {
            Substitute<ISaveCaseWorkspace>(services, store);
            Substitute<ICaseReportGenerationStore>(services,
                new ReportsPerWork(store.CaseId) { Audit = null, Inspection = null });
            Substitute<ICaseReportSendHistoryQueries>(services, new SendsPerWork());
            Substitute<ICaseReportSnapshotSource>(services, source);
        }, keepDatabase: true);
        Assert.Contains("data-lands-on-first-report", await workspace.GetWorkspaceAsync(), StringComparison.Ordinal);

        source.Moved = true;
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/Cases/{store.CaseId:D}?handler=Save")
        {
            Content = workspace.MutationForm(Guid.NewGuid().ToString("N"), "Claim corrected",
                ("claimantName", "Updated claimant"), ("section", "claim"))
        };
        request.Headers.Add("X-Requested-With", "fetch");
        request.Headers.Accept.ParseAdd("text/html");
        using var response = await workspace.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var answer = await response.Content.ReadAsStringAsync();

        Assert.DoesNotContain("data-case-aside", answer, StringComparison.Ordinal);
        Assert.Contains("handler=CreateAudit", answer, StringComparison.Ordinal);
        Assert.DoesNotContain("data-lands-on-first-report", answer, StringComparison.Ordinal);
    }

    /// <summary>
    /// Create audit pressed with the offer showing comes back on the first
    /// report's own Report section, in or out of an edit session, and Generate
    /// report there asks for the first report. A refused press names no view.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnEarlyCreateAuditReturnsToTheFirstReportsOwnReportSection(bool inSession)
    {
        var store = FirstReportCase(CaseType.Inspection, gridChanges: true);
        var audit = new RecordingCreateAudit { Refusal = AuditRefusal.Held };
        using var workspace = await EnterEngineerEditModeAsync(store, services =>
        {
            Substitute<ICreateAudit>(services, audit);
            Substitute<ICaseReportGenerationStore>(services,
                new ReportsPerWork(store.CaseId) { Audit = null, Inspection = null });
            Substitute<ICaseReportSendHistoryQueries>(services, new SendsPerWork());
            Substitute<ICaseReportSnapshotSource>(services,
                new AssessmentReportDraftWebTests.FakeProjectionSource(
                    AssessmentReportDraftWebTests.ReadyInput(store.CaseId)));
        }, keepDatabase: true);

        async Task<string> PressAsync(bool created)
        {
            var fields = new List<(string, string)>
            {
                ("id", store.CaseId.ToString("D")),
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", Guid.NewGuid().ToString("N")),
                ("view", "inspection"),
                ("section", "report")
            };
            if (inSession) fields.Add(("editLeaseToken", store.LeaseToken));
            using var response = await workspace.Client.PostAsync(
                $"/Cases/{store.CaseId:D}?handler=CreateAudit", Form(workspace.AntiforgeryToken, [.. fields]));
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            var location = response.Headers.Location?.OriginalString ?? string.Empty;
            Assert.StartsWith($"/Cases/{store.CaseId:D}?", location, StringComparison.Ordinal);
            Assert.Equal(created, location.Contains("view=inspection", StringComparison.Ordinal));
            Assert.Equal(created, location.Contains("view=", StringComparison.Ordinal));
            Assert.Contains("section=report", location, StringComparison.Ordinal);
            if (!inSession) store.LeaseHolder = null;
            return WebUtility.HtmlDecode(await GetHtmlAsync(workspace.Client, location));
        }

        var refused = await PressAsync(created: false);
        Assert.Contains("A held case cannot have an audit created from it.", refused, StringComparison.Ordinal);
        Assert.Empty(audit.Requests);

        audit.Refusal = null;
        store.GiveAudit(InspectionSentAtUtc, inspectionSent: false);
        var landed = await PressAsync(created: true);

        Assert.Single(audit.Requests);
        Assert.Contains(
            CaseWorkspaceLabels.ReportDelivery.Generate(false), NextAction(landed), StringComparison.Ordinal);
        var generate = Regex.Match(
            landed, "<form[^>]*handler=GenerateReport[^>]*>.*?</form>", RegexOptions.Singleline).Value;
        Assert.Contains("name=\"view\" value=\"inspection\"", generate, StringComparison.Ordinal);
    }

    private static RecordingCaseDetailsStore FirstReportCase(CaseType caseType, bool gridChanges)
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportPreparation,
            SummaryCaseType = caseType,
            AssignedEngineerId = Guid.NewGuid(),
            AuditWorkflow = AuditWorkflowKind.OriginalEngineerReport,
            PrimaryCourtPartsChange = gridChanges,
            AcceptWorkspaceSaves = true
        };
        store.Works = new(new CaseWork(store.CaseId, store.CaseId, CaseWorkKind.Primary, InspectionSentAtUtc), null);
        return store;
    }

    private sealed class MovingSnapshotSource(ICaseReportSnapshotSource inner) : ICaseReportSnapshotSource
    {
        public bool Moved { get; set; }

        public Task<CaseReportFreezeInputs?> GetAsync(
            Guid caseId, ActionActor actor, CaseWorkSelector work, ReportProjectionReuse? reuse,
            CancellationToken cancellationToken) =>
            Moved
                ? throw new CaseVersionConflictException(caseId, 0, 1)
                : inner.GetAsync(caseId, actor, work, reuse, cancellationToken);
    }

    [Fact]
    public async Task APostNamingAPrimaryViewForASecondCaseReachesNoHandler()
    {
        var store = PairedStandaloneAudit();
        using var workspace = await EnterEditModeAsync(store, services =>
        {
            Substitute<IUnlinkReportEvidence>(services, store);
            Substitute<IGetCaseKind>(services, new FixedCaseKind(CaseType.Audit));
        });

        using var refused = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}/Tasks?handler=UnlinkReportEvidence",
            Form(
                workspace.AntiforgeryToken,
                ("id", Guid.NewGuid().ToString("D")),
                ("expectedVersion", store.CaseVersion.ToString(CultureInfo.InvariantCulture)),
                ("operationKey", "link-other-case"),
                ("editLeaseToken", store.LeaseToken),
                ("reason", "Report sent"),
                ("evidenceId", Guid.NewGuid().ToString("D")),
                ("declarationId", Guid.NewGuid().ToString("D")),
                ("view", "primary")));

        Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        Assert.Empty(store.EvidenceUnlinks);
    }

    [Fact]
    public async Task AnExportNamingTheInspectionViewOfAStandaloneAuditIsNotRun()
    {
        var store = PairedStandaloneAudit();
        var export = new CountingExport();
        using var workspace = await EnterEditModeAsync(store, services =>
        {
            Substitute<IExportCaseBundle>(services, export);
            Substitute<IGetCaseKind>(services, new FixedCaseKind(CaseType.Audit));
        });

        using var refused = await workspace.Client.PostAsync(
            $"/Cases/{store.CaseId:D}/Documents/Export?handler=Bundle",
            Form(
                workspace.AntiforgeryToken,
                ("operationKey", "export-wrong-view"),
                ("view", "inspection")));

        Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        Assert.Equal(0, export.Calls);
    }

    private sealed class CountingExport : IExportCaseBundle
    {
        public int Calls { get; private set; }

        public Task<ExportCaseBundleResult?> ExecuteAsync(
            ExportCaseBundleRequest request,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult<ExportCaseBundleResult?>(null);
        }
    }

    private sealed class FixedCaseKind(CaseType kind) : IGetCaseKind
    {
        public Task<CaseType?> ExecuteAsync(Guid caseId, CancellationToken cancellationToken) =>
            Task.FromResult<CaseType?>(kind);
    }

    private static string ViewsCard(string html)
    {
        var start = html.IndexOf("data-case-views>", StringComparison.Ordinal);
        Assert.True(start >= 0, "The Views card is not rendered.");
        var end = html.IndexOf("</section>", start, StringComparison.Ordinal);
        return html[start..end];
    }

    private static string ViewRow(string card, string key)
    {
        var start = card.IndexOf($"data-case-view-row=\"{key}\"", StringComparison.Ordinal);
        Assert.True(start >= 0, $"The {key} view row is not rendered.");
        var end = card.IndexOf("</div>", start, StringComparison.Ordinal);
        return card[start..end];
    }

    /// <summary>The aside's Next action card.</summary>
    private static string NextAction(string html)
    {
        var card = NextActionRegex().Match(html);
        Assert.True(card.Success, "The Next action card is not rendered.");
        return card.Value;
    }

    /// <summary>The aside draws no Next action card at all.</summary>
    private static void AssertNoNextActionCard(string html)
    {
        Assert.False(NextActionRegex().IsMatch(html), "A Next action card is rendered.");
        Assert.DoesNotContain("data-next-action", html, StringComparison.Ordinal);
    }

    /// <summary>The report card's status line.</summary>
    private static string ReportStatus(string report)
    {
        var start = report.IndexOf("data-report-status", StringComparison.Ordinal);
        Assert.True(start >= 0, "The report card's status is not rendered.");
        var end = report.IndexOf("</div>", start, StringComparison.Ordinal);
        return report[start..end];
    }

    private static string ReportSentOverviewCell(string html)
    {
        var match = Regex.Match(
            html,
            $"<div class=\\\"fc ro\\\"><span class=\\\"lbl\\\">{Regex.Escape(Frame.ReportSent)}</span><div class=\\\"fv\\\">.*?</div></div>",
            RegexOptions.Singleline | RegexOptions.CultureInvariant);
        Assert.True(match.Success, "The overview's Report sent cell is not rendered.");
        return match.Value;
    }

    /// <summary>The store's page frame with the open tasks the frame reads once Report sent is recorded.</summary>
    private sealed class PageFrameWithOpenTasks(
        RecordingCaseDetailsStore store,
        IReadOnlyList<Pegasus.Core.Tasks.CaseOpenTask> openTasks) : IGetCasePageFrame
    {
        public async Task<CasePageFrame?> ExecuteAsync(GetCaseSectionQuery query, CancellationToken cancellationToken) =>
            await ((IGetCasePageFrame)store).ExecuteAsync(query, cancellationToken) is { } frame
                ? frame with { OpenTasks = openTasks }
                : null;
    }

    /// <summary>
    /// Staff reads that count the sign-off list reads, the assigned Engineer's
    /// name reads and the summary reads of that Engineer a name never needs.
    /// </summary>
    private sealed class CountingStaffAccounts(Guid engineerId, string userName) : IStaffAccountQueries
    {
        private int engineerNameReads;
        private int signOffListReads;
        private int summaryReads;

        public int EngineerNameReads => Volatile.Read(ref engineerNameReads);

        public int SignOffListReads => Volatile.Read(ref signOffListReads);

        public int SummaryReads => Volatile.Read(ref summaryReads);

        public Task<IReadOnlyDictionary<Guid, string>> GetNamesAsync(
            IReadOnlyCollection<Guid> staffIds,
            CancellationToken cancellationToken)
        {
            if (!staffIds.Contains(engineerId))
            {
                return Task.FromResult<IReadOnlyDictionary<Guid, string>>(new Dictionary<Guid, string>());
            }

            Interlocked.Increment(ref engineerNameReads);
            return Task.FromResult<IReadOnlyDictionary<Guid, string>>(
                new Dictionary<Guid, string> { [engineerId] = userName });
        }

        public Task<IReadOnlyList<SignOffEngineerProfile>> ListSignOffEngineersAsync(
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref signOffListReads);
            return Task.FromResult<IReadOnlyList<SignOffEngineerProfile>>([]);
        }

        public Task<StaffAccountSummary?> GetAsync(Guid staffId, CancellationToken cancellationToken)
        {
            if (staffId == engineerId)
            {
                Interlocked.Increment(ref summaryReads);
            }

            return Task.FromResult<StaffAccountSummary?>(null);
        }

        public Task<IReadOnlyList<StaffAccountSummary>> GetManyAsync(
            IReadOnlyCollection<Guid> staffIds,
            CancellationToken cancellationToken)
        {
            if (staffIds.Contains(engineerId))
            {
                Interlocked.Increment(ref summaryReads);
            }

            return Task.FromResult<IReadOnlyList<StaffAccountSummary>>([]);
        }

        public Task<StaffAccountQuerySlice> ListAsync(int offset, int limit, CancellationToken cancellationToken) =>
            Task.FromResult(new StaffAccountQuerySlice([], false));

        public Task<SignOffSignature?> GetSignOffSignatureAsync(Guid staffId, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Not used by these tests.");
    }

    /// <summary>A reading client with the recording store and any further substitutions.</summary>
    private sealed class ReadingHost : IDisposable
    {
        private readonly IntakeWebApplicationFactory baseFactory = new();
        private readonly WebApplicationFactory<Program> factory;

        public ReadingHost(RecordingCaseDetailsStore store, Action<IServiceCollection>? substitute = null)
        {
            factory = baseFactory.WithWebHostBuilder(builder =>
                builder.ConfigureServices(services =>
                {
                    Substitute<IGetCaseEditBasis>(services, store);
                    SubstituteDetailsPageReaders(services, store);
                    substitute?.Invoke(services);
                }));
            Client = factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false,
                BaseAddress = new Uri("https://localhost")
            });
        }

        public HttpClient Client { get; }

        public async Task<string> ReadAsync(string path) =>
            WebUtility.HtmlDecode(await GetHtmlAsync(Client, path));

        public void Dispose()
        {
            Client.Dispose();
            factory.Dispose();
            baseFactory.Dispose();
        }
    }

    /// <summary>
    /// Each work's current generation: the Audit's for the current work, the
    /// Inspection's for the primary one. Only the reads the Case page makes
    /// are answered.
    /// </summary>
    // The other work's report is in the send dialog only: an unticked Files
    // row naming its generation, with its version beside it (v48 item D).
    private static void AssertOffersOnlyTheOtherReportsChoice(string send, CaseReportGenerationRecord other)
    {
        var id = other.Id.ToString("D");
        Assert.Matches(
            $"<input type=\"checkbox\" id=\"report-attach-other\" name=\"secondGenerationId\" value=\"{id}\"\\s+data-report-attach-other-report[^>]*/>",
            send);
        Assert.DoesNotMatch(
            $"<input type=\"checkbox\" id=\"report-attach-other\"[^>]*checked",
            send);
        Assert.Contains(
            $"<input type=\"hidden\" name=\"secondExpectedGenerationVersion\" value=\"{other.Version}\" />",
            send,
            StringComparison.Ordinal);
        Assert.Single(Regex.Matches(send, $"name=\"secondGenerationId\" value=\"{Regex.Escape(id)}\""));
    }

    /// <summary>The Send report dialog's markup (v48), backdrop to its form's close.</summary>
    private static string SendDialog(string html)
    {
        var start = html.IndexOf("id=\"case-send-report-dialog\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "The Send report dialog is not rendered.");
        var end = html.IndexOf("</form>", start, StringComparison.Ordinal);
        return html[start..end];
    }

    /// <summary>
    /// The Original report box's own-report figures, after Figures and the
    /// same on both views: the Inspection report as generated, with its
    /// salvage and settlement as it was a Total loss, and its Engineer's Value
    /// with the guide its basis card came from. The guide is the one the
    /// snapshot froze: a card re-applied since names another, and the box
    /// still reads the frozen one and no valuation.
    /// </summary>
    [Fact]
    public async Task BothViewsDrawOurOwnReportsFiguresInTheOriginalReportBox()
    {
        var store = AuditedCase();
        var reports = new ReportsPerWork(store.CaseId);
        var inspection = reports.Inspection!;
        var appliedId = Guid.NewGuid();
        var guideId = Guid.NewGuid();
        reports.Inspection = inspection with
        {
            Snapshot = inspection.Snapshot with
            {
                EngineerValue = 5000m,
                AppliedValuationId = appliedId,
                EngineerValueGuide = Pegasus.Core.Assessment.ValuationSource.Cazana,
                Report = inspection.Snapshot.Report with
                {
                    Outcome = AssessmentReportOutcome.TotalLoss,
                    EngineerValue = 5000m,
                    SalvageCategory = "S",
                    SalvageValue = 1250m
                }
            }
        };
        // The live rows now name Glass's: the Engineer re-applied another card.
        var valuations = new ValuationLists(store.CaseId, appliedId, guideId, Pegasus.Core.Assessment.ValuationSource.Glasses);
        using var host = new ReadingHost(store, services =>
        {
            Substitute<ICaseReportGenerationStore>(services, reports);
            Substitute<Pegasus.Core.Assessment.IListAppliedValuations>(services, valuations);
            Substitute<Pegasus.Core.Assessment.IListCaseValuations>(services, valuations);
        });

        var html = await host.ReadAsync($"/Cases/{store.CaseId:D}");

        Assert.True(
            html.IndexOf("data-original-report-box", StringComparison.Ordinal)
                > html.IndexOf("data-figures>", StringComparison.Ordinal),
            "Original report must follow Figures.");
        var box = OriginalReportBox(html);
        Assert.Contains($"<h2>{Frame.OriginalReport}</h2>", box, StringComparison.Ordinal);
        Assert.Contains(
            $"<span aria-current=\"true\" tabindex=\"-1\">{Frame.InspectionView} · {Reference}</span>",
            box,
            StringComparison.Ordinal);
        Assert.Equal(
            string.Create(CultureInfo.GetCultureInfo("en-GB"), $"£{inspection.Snapshot.Costs.Printed.Gross:N2}"),
            OriginalReportFigure(box, OriginalReportFields.RepairCostIncVat));
        Assert.Equal("Total loss", OriginalReportFigure(box, AssessmentVocabulary.OriginalReportOutcome));
        Assert.Equal("S", OriginalReportFigure(box, OriginalReportFields.SalvageCategory));
        Assert.Equal("£1,250.00", OriginalReportFigure(box, OriginalReportFields.SalvageValue));
        Assert.Equal("£5,000.00 (Cazana)", OriginalReportFigure(box, OriginalReportFields.EngineersValue));
        // The value less the salvage.
        Assert.Equal("£3,750.00", OriginalReportFigure(box, "settlement"));
        Assert.Null(OriginalReportFigure(box, AssessmentVocabulary.OriginalReportAssessor));
        Assert.DoesNotContain(CaseWorkSelector.Primary, valuations.AppliedReads);
        Assert.DoesNotContain(CaseWorkSelector.Primary, valuations.CardReads);

        var inspectionBox = OriginalReportBox(await host.ReadAsync($"/Cases/{store.CaseId:D}?view=inspection"));
        Assert.Equal("£5,000.00 (Cazana)", OriginalReportFigure(inspectionBox, OriginalReportFields.EngineersValue));
    }

    /// <summary>The Original report box's markup.</summary>
    private static string OriginalReportBox(string html)
    {
        var start = html.IndexOf("data-original-report-box", StringComparison.Ordinal);
        Assert.True(start >= 0, "The Original report box is not rendered.");
        return html[start..html.IndexOf("</section>", start, StringComparison.Ordinal)];
    }

    /// <summary>What a row of the box reads, or null when it has no such row.</summary>
    private static string? OriginalReportFigure(string box, string key) =>
        Regex.Match(
            box,
            $"data-original-report-field=\"{Regex.Escape(key)}\">.*?<dd[^>]*>([^<]*)</dd>",
            RegexOptions.Singleline) is { Success: true } row
                ? row.Groups[1].Value
                : null;

    private static readonly ReportGuideSources CazanaOnly = new([Pegasus.Core.Assessment.ValuationSource.Cazana]);

    private static readonly ReportGuideSources CazanaAndGlasses =
        new([Pegasus.Core.Assessment.ValuationSource.Cazana, Pegasus.Core.Assessment.ValuationSource.Glasses]);

    /// <summary>
    /// A snapshot frozen before the guide was kept names its guide
    /// only when its report was taken from a single guide; with two, the
    /// Engineer's Value is drawn without brackets.
    /// </summary>
    [Fact]
    public async Task AnOlderSnapshotNamesItsGuideOnlyWhenItHeldOne()
    {
        var store = AuditedCase();
        var reports = new ReportsPerWork(store.CaseId);
        var inspection = reports.Inspection!;
        var snapshot = inspection.Snapshot with
        {
            EngineerValue = 5000m,
            AppliedValuationId = Guid.NewGuid(),
            EngineerValueGuide = null,
        };
        var valuations = new ValuationLists(store.CaseId, Guid.NewGuid(), Guid.NewGuid(), Pegasus.Core.Assessment.ValuationSource.Glasses);
        using var host = new ReadingHost(store, services =>
        {
            Substitute<ICaseReportGenerationStore>(services, reports);
            Substitute<Pegasus.Core.Assessment.IListAppliedValuations>(services, valuations);
            Substitute<Pegasus.Core.Assessment.IListCaseValuations>(services, valuations);
        });

        reports.Inspection = inspection with
        {
            Snapshot = snapshot with { Guides = CazanaOnly }
        };
        Assert.Equal(
            "£5,000.00 (Cazana)",
            OriginalReportFigure(
                OriginalReportBox(await host.ReadAsync($"/Cases/{store.CaseId:D}")), OriginalReportFields.EngineersValue));

        reports.Inspection = inspection with
        {
            Snapshot = snapshot with { Guides = CazanaAndGlasses }
        };
        Assert.Equal(
            "£5,000.00",
            OriginalReportFigure(
                OriginalReportBox(await host.ReadAsync($"/Cases/{store.CaseId:D}")), OriginalReportFields.EngineersValue));
        Assert.DoesNotContain(CaseWorkSelector.Primary, valuations.AppliedReads);
    }

    /// <summary>
    /// The box's rows follow our report: a Repairable Inspection report has no
    /// salvage or settlement row, and a typed Engineer's Value names no guide;
    /// before any Inspection report exists the box draws the absent glyph.
    /// A Case without its Audit or a marked report has no box.
    /// </summary>
    [Fact]
    public async Task TheOriginalReportBoxFollowsOurOwnReport()
    {
        var store = AuditedCase();
        var reports = new ReportsPerWork(store.CaseId);
        reports.Inspection = reports.Inspection! with
        {
            Snapshot = reports.Inspection!.Snapshot with { EngineerValue = 4200m, AppliedValuationId = null }
        };
        var valuations = new ValuationLists(store.CaseId, Guid.NewGuid(), Guid.NewGuid(), Pegasus.Core.Assessment.ValuationSource.Glasses);
        using (var host = new ReadingHost(store, services =>
        {
            Substitute<ICaseReportGenerationStore>(services, reports);
            Substitute<Pegasus.Core.Assessment.IListAppliedValuations>(services, valuations);
            Substitute<Pegasus.Core.Assessment.IListCaseValuations>(services, valuations);
        }))
        {
            var html = await host.ReadAsync($"/Cases/{store.CaseId:D}");
            var box = OriginalReportBox(html);
            Assert.Null(OriginalReportFigure(box, OriginalReportFields.SalvageValue));
            Assert.Null(OriginalReportFigure(box, "settlement"));
            Assert.Equal("£4,200.00", OriginalReportFigure(box, OriginalReportFields.EngineersValue));
            // A typed value names no calculation row, so it names no guide.
            Assert.DoesNotContain(CaseWorkSelector.Primary, valuations.AppliedReads);

            reports.Inspection = null;
            var absent = OriginalReportBox(await host.ReadAsync($"/Cases/{store.CaseId:D}"));
            Assert.Equal("—", OriginalReportFigure(absent, OriginalReportFields.RepairCostIncVat));
            Assert.Equal("—", OriginalReportFigure(absent, OriginalReportFields.EngineersValue));
            Assert.Null(OriginalReportFigure(absent, OriginalReportFields.SalvageValue));
        }

        var single = new RecordingCaseDetailsStore { SummaryCaseType = CaseType.Inspection };
        var singleValuations = new ValuationLists(single.CaseId, Guid.NewGuid(), Guid.NewGuid(), Pegasus.Core.Assessment.ValuationSource.Glasses);
        using var singleHost = new ReadingHost(single, services =>
        {
            Substitute<Pegasus.Core.Assessment.IListAppliedValuations>(services, singleValuations);
            Substitute<Pegasus.Core.Assessment.IListCaseValuations>(services, singleValuations);
        });
        Assert.DoesNotContain("data-original-report-box", await singleHost.ReadAsync($"/Cases/{single.CaseId:D}"), StringComparison.Ordinal);
        Assert.Empty(singleValuations.AppliedReads);
        Assert.Empty(singleValuations.CardReads);
    }

    /// <summary>
    /// The primary work's one applied valuation and the guide card it was
    /// calculated from, answering only the reads the box makes.
    /// </summary>
    private sealed class ValuationLists(Guid caseId, Guid appliedId, Guid guideId, Pegasus.Core.Assessment.ValuationSource source)
        : Pegasus.Core.Assessment.IListAppliedValuations, Pegasus.Core.Assessment.IListCaseValuations
    {
        public List<CaseWorkSelector> AppliedReads { get; } = [];

        public List<CaseWorkSelector> CardReads { get; } = [];

        Task<IReadOnlyList<Pegasus.Core.Assessment.AppliedValuation>> Pegasus.Core.Assessment.IListAppliedValuations.ExecuteAsync(
            Guid forCase, CaseWorkSelector work, CancellationToken cancellationToken)
        {
            AppliedReads.Add(work);
            var calculation = new Pegasus.Core.Assessment.ValuationCalculation(5000m, false, 0m, 5000m, null, 0m, [], 0m, 0m, 5000m);
            return Task.FromResult<IReadOnlyList<Pegasus.Core.Assessment.AppliedValuation>>(
            [
                new(appliedId, caseId, 3, guideId, InspectionSentAtUtc, calculation, 5000m, "test", InspectionSentAtUtc, "Applied.", "test")
            ]);
        }

        Task<decimal?> Pegasus.Core.Assessment.IListAppliedValuations.SuggestedPriorTotalLossAsync(
            Guid forCase, CaseWorkSelector work, CancellationToken cancellationToken) =>
            Task.FromResult<decimal?>(null);

        Task<IReadOnlyList<Pegasus.Core.Assessment.CaseValuation>> Pegasus.Core.Assessment.IListCaseValuations.ExecuteAsync(
            Guid forCase, CaseWorkSelector work, CancellationToken cancellationToken)
        {
            CardReads.Add(work);
            return Task.FromResult<IReadOnlyList<Pegasus.Core.Assessment.CaseValuation>>(
            [
                new(guideId, caseId, new(source, new DateOnly(2031, 5, 1), new TimeOnly(9, 0), null, 5000m, 4500m), "test", InspectionSentAtUtc)
            ]);
        }
    }

    /// <summary>
    /// Each work's report sends Graph accepted whose Sent item is not yet
    /// observed, as the send history counts them.
    /// </summary>
    internal sealed class SendsPerWork : ICaseReportSendHistoryQueries
    {
        public int Inspection { get; set; }

        public int Audit { get; set; }
        public bool AnySent { get; set; }

        public Task<CaseReportSendHistory> GetAsync(
            Guid caseId, CaseWorkSelector work, CancellationToken cancellationToken) =>
            Task.FromResult(new CaseReportSendHistory(
                0, null, work == CaseWorkSelector.Primary ? Inspection : Audit) { AnySend = AnySent });
    }

    internal sealed class ReportsPerWork(Guid caseId) : ICaseReportGenerationStore
    {
        /// <summary>The Audit's current generation; null while it has none.</summary>
        public CaseReportGenerationRecord? Audit { get; set; } = Generation(caseId, AuditReference, CaseWorkKind.Audit);

        /// <summary>The Inspection's current generation; null while it has none.</summary>
        public CaseReportGenerationRecord? Inspection { get; set; } = Generation(caseId, Reference, CaseWorkKind.Primary);

        public List<CaseWorkSelector> CurrentReads { get; } = [];

        public Task<CaseReportGenerationRecord?> GetCurrentAsync(
            ActionActor actor, Guid id, CaseWorkSelector work, CancellationToken cancellationToken)
        {
            CurrentReads.Add(work);
            return Task.FromResult(work == CaseWorkSelector.Primary ? Inspection : Audit);
        }

        public Task<CaseReportGenerationRecord> GetForDeliveryAsync(
            SendCaseReportRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CaseReportGenerationRecord?> GetAsync(
            ActionActor actor, Guid id, Guid generationId, CancellationToken cancellationToken) =>
            Task.FromResult(
                generationId == Inspection?.Id ? Inspection : generationId == Audit?.Id ? Audit : null);

        public Task<IReadOnlyList<CaseReportGenerationRecord>> ListAsync(
            ActionActor actor, Guid id, CaseWorkSelector work, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CaseReportGenerationRecord>>(
                (work == CaseWorkSelector.Primary ? Inspection : Audit) is { } current ? [current] : []);

        public Task<CaseReportFreezeResult> FreezeAsync(
            FreezeCaseReportGenerationRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CaseReportGenerationRecord> ConfirmArtifactAsync(
            ConfirmCaseReportArtifactRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CaseReportGenerationRecord> RecordArtifactOutcomeAsync(
            RecordCaseReportArtifactOutcomeRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<int> MarkStaleAsync(Guid id, string reasonCode, CancellationToken cancellationToken) =>
            Task.FromResult(0);

        public Task RecordDraftPreviewedAsync(
            RecordCaseReportDraftPreviewedRequest request, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        /// <summary>One confirmed, stored generation of <paramref name="kind"/>'s work, referenced <paramref name="reference"/>.</summary>
        public static CaseReportGenerationRecord Generation(Guid caseId, string reference, CaseWorkKind kind)
        {
            var input = AssessmentReportDraftWebTests.ReadyInput(caseId);
            var report = AssessmentReportProjection.Project(input).Snapshot!;
            var generationId = Guid.NewGuid();
            var snapshot = new CaseReportGenerationSnapshot(
                caseId, 0, reference, "operation-1", CaseReportActor.None, InspectionSentAtUtc,
                Guid.NewGuid(), new string('a', 64), "image/png", input.CurrentEstimate!.SpecificationId, input.CurrentEstimate.Version,
                report.Costs, report.EngineerValue, Guid.NewGuid(),
                report.Content, report.Guides, report.ReportDate,
                report.AgreedFee, report.FeeDescriptionLines, [], [],
                AssessmentReportContract.TemplateVersion, "fake", report)
            {
                CurrentEstimate = input.CurrentEstimate
            };
            return new(
                generationId, caseId, 0, 1, new string('b', 64), snapshot,
                AssessmentReportContract.TemplateVersion, "fake",
                CaseReportGenerationState.Confirmed, InspectionSentAtUtc, null,
                [
                    new(
                        Guid.NewGuid(), generationId, CaseReportArtifactKind.AssessmentReport,
                        CaseReportArtifactStatus.Confirmed, "operation-1",
                        Guid.NewGuid(), Guid.NewGuid(), new string('c', 64), 3,
                        reference + "_report.pdf", "application/pdf",
                        null, null, null, null),
                ])
            {
                WorkId = kind == CaseWorkKind.Primary ? caseId : Guid.NewGuid(),
                WorkKind = kind
            };
        }
    }

    /// <summary>The Create audit use case, recorded rather than run.</summary>
    private sealed class RecordingCreateAudit : ICreateAudit
    {
        public List<CreateAuditRequest> Requests { get; } = [];

        public AuditRefusal? Refusal { get; set; }
        public string? IssuedToken { get; init; }
        public string? RetainedToken { get; init; }
        public bool Replay { get; init; }
        public bool Conflict { get; init; }

        public Task<CreateAuditResult> ExecuteAsync(CreateAuditRequest request, CancellationToken cancellationToken)
        {
            if (Conflict) throw new CaseVersionConflictException(request.CaseId, request.ExpectedVersion, request.ExpectedVersion);
            if (Refusal is { } refusal)
            {
                throw new AuditCreationException(request.CaseId, refusal);
            }
            Requests.Add(request);
            return Task.FromResult(new CreateAuditResult(
                new CaseIdentity(request.CaseId, "QDOS", 2031, 42, Reference),
                Guid.NewGuid(),
                AuditReference,
                Replay) { IssuedSessionToken = IssuedToken, RetainedSessionToken = RetainedToken });
        }
    }

    /// <summary>Generate report on the Inspection work: stores one confirmed generation as the Inspection's current one.</summary>
    private sealed class InspectionReportGenerator(ReportsPerWork reports, Guid caseId) : IGenerateCaseReport
    {
        public List<GenerateCaseReportRequest> Requests { get; } = [];

        public Task<CaseReportGenerationResult> ExecuteAsync(
            GenerateCaseReportRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            reports.Inspection = ReportsPerWork.Generation(caseId, Reference, CaseWorkKind.Primary);
            return Task.FromResult(new CaseReportGenerationResult(
                CaseReportGenerationOutcome.Generated, reports.Inspection, []));
        }
    }

    /// <summary>
    /// The report use cases, recorded rather than run: each refuses after
    /// recording, the way a use case states its own refusal, so the page
    /// answers with its redirect.
    /// </summary>
    private sealed class RecordingReportCommands
        : IGenerateCaseReport, ISendCaseReport
    {
        public List<object> Calls { get; } = [];

        public Task<CaseReportGenerationResult> ExecuteAsync(
            GenerateCaseReportRequest request, CancellationToken cancellationToken)
        {
            Calls.Add(request);
            throw new InvalidOperationException("Recorded.");
        }

        public Task<StaffMailOperation> ExecuteAsync(
            SendCaseReportRequest request, CancellationToken cancellationToken)
        {
            Calls.Add(request);
            throw new InvalidOperationException("Recorded.");
        }
    }
}
