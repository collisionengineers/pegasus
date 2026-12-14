using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Workflow;
using Pegasus.Web.Pages.Cases;
using Pegasus.Web.Presentation;
using static Pegasus.IntegrationTests.CaseWebTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The Original report box of a Case with marked reports: which reports it
/// lists and under what names, the one it shows, its figures, and the changes
/// a save takes from it.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class CaseOriginalReportBoxWebTests
{
    private static readonly Guid First = new("11111111-1111-4111-8111-111111111111");
    private static readonly Guid Second = new("22222222-2222-4222-8222-222222222222");
    private static readonly OurOriginalReport Ours = new("Inspection · QDOS3100042", null);

    private static readonly MarkedOriginalReport Connexus = Report(
        First,
        "connexus.pdf",
        (AssessmentVocabulary.OriginalReportAssessor, "Connexus Vehicle Assessors"),
        (AssessmentVocabulary.OriginalReportOutcome, "repairable"),
        (OriginalReportFields.RepairCostIncVat, "6143.90"),
        (OriginalReportFields.Reference, "CVA-1"));

    private static readonly MarkedOriginalReport Laird = Report(
        Second,
        "laird.pdf",
        (AssessmentVocabulary.OriginalReportAssessor, "Laird Assessors"),
        (AssessmentVocabulary.OriginalReportOutcome, "total_loss"),
        (OriginalReportFields.EngineersValue, "5000.00"),
        (OriginalReportFields.SalvageValue, "1250.00"),
        (OriginalReportFields.Mileage, "30500"),
        (OriginalReportFields.MileageUnit, "kilometres"),
        (OriginalReportFields.MinimumRepairDays, "4"),
        (OriginalReportFields.MaximumRepairDays, "6"),
        (OriginalReportFields.Reference, "LA-2"));

    [Fact]
    public void ACaseWithNoReportHasNoBox() => Assert.Null(OriginalReportBoxView.Of([], null, null, editing: true));

    [Fact]
    public void ThirdPartyReportsComeInMarkOrderAndOursShowsFirstOnceTheAuditExists()
    {
        var before = OriginalReportBoxView.Of([Connexus, Laird], null, null, editing: false)!;
        Assert.Equal(First.ToString("D"), before.Shown.Key);
        Assert.Equal(2, before.Reports.Count);

        var after = OriginalReportBoxView.Of([Connexus, Laird], Ours, null, editing: false)!;
        Assert.Collection(
            after.Reports,
            report => Assert.Equal("Connexus Vehicle Assessors · CVA-1", report.Name),
            report => Assert.Equal("Laird Assessors · LA-2", report.Name),
            report => Assert.Equal(Ours.Name, report.Name));
        Assert.Equal(OriginalReportBoxView.OursKey, after.Shown.Key);

        Assert.Equal(
            Second, OriginalReportBoxView.Of([Connexus, Laird], Ours, Second.ToString("D"), editing: false)!.OccurrenceId);
        Assert.Equal(
            OriginalReportBoxView.OursKey,
            OriginalReportBoxView.Of([Connexus, Laird], Ours, "unknown", editing: false)!.Shown.Key);
    }

    /// <summary>
    /// A report is named by its assessor and reference only when both were
    /// read and no other report on the Case shares them.
    /// </summary>
    [Fact]
    public void AReportWithoutAUniqueNameIsNamedByItsFile()
    {
        var twin = Connexus with { OccurrenceId = Second, FileName = "connexus-again.pdf" };
        Assert.Collection(
            OriginalReportBoxView.Of([Connexus, twin], null, null, editing: false)!.Reports,
            report => Assert.Equal("connexus.pdf", report.Name),
            report => Assert.Equal("connexus-again.pdf", report.Name));

        var unnamed = Report(Second, "unnamed.pdf", (OriginalReportFields.RepairCostIncVat, "10.00"));
        Assert.Equal(
            "unnamed.pdf",
            Assert.Single(OriginalReportBoxView.Of([unnamed], null, null, editing: false)!.Reports).Name);
    }

    /// <summary>
    /// A report nothing was read from is listed while nothing else has a
    /// figure, or while staff edit; our own report always counts as one that
    /// has.
    /// </summary>
    [Fact]
    public void AReportWithNoFiguresIsListedOnlyWhereItIsNeeded()
    {
        var unread = new MarkedOriginalReport(
            Second, "scan.pdf", OriginalReportReadState.Unreadable, new Dictionary<string, string>(), []);

        var alone = Assert.Single(OriginalReportBoxView.Of([unread], null, null, editing: false)!.Reports);
        Assert.True(alone.CouldNotBeRead);
        Assert.False(Assert.Single(OriginalReportBoxView.Of(
            [unread with { ReadState = OriginalReportReadState.AwaitingOcr }], null, null, editing: false)!.Reports).CouldNotBeRead);
        Assert.Equal(
            First.ToString("D"),
            Assert.Single(OriginalReportBoxView.Of([Connexus, unread], null, null, editing: false)!.Reports).Key);
        Assert.Equal(
            OriginalReportBoxView.OursKey,
            Assert.Single(OriginalReportBoxView.Of([unread], Ours, null, editing: false)!.Reports).Key);
        Assert.Equal(3, OriginalReportBoxView.Of([Connexus, unread], Ours, null, editing: true)!.Reports.Count);
    }

    [Fact]
    public void ATotalLossShowsItsSalvageAndSettlementAndARepairableReportDoesNot()
    {
        var totalLoss = OriginalReportBoxView.Of([Laird], null, null, editing: false)!;
        Assert.Equal("£3,750.00", Text(totalLoss, "settlement"));
        Assert.Equal("30,500 kilometres", Text(totalLoss, OriginalReportFields.Mileage));
        Assert.Equal("4–6 days", Text(totalLoss, OriginalReportFields.MinimumRepairDays));

        var repairable = OriginalReportBoxView.Of([Connexus], null, null, editing: false)!;
        Assert.DoesNotContain(repairable.Figures, row => row.Key == "settlement" || row.Key == OriginalReportFields.SalvageValue);
        Assert.Null(Text(repairable, OriginalReportFields.LabourRate));
        // A figure the report did not print is no row under Show more.
        Assert.Equal(OriginalReportFields.Reference, Assert.Single(repairable.More).Key);
    }

    /// <summary>
    /// A contract repair's sum is the line under the repair cost, which then
    /// has none. A report that prints no such sum has no such line; staff can
    /// type one while editing.
    /// </summary>
    [Fact]
    public void AContractRepairHasItsOwnLineUnderTheRepairCost()
    {
        var contract = Report(Second, "sprint.pdf", (OriginalReportFields.ContractRepair, "8250.00"));

        var box = OriginalReportBoxView.Of([contract], null, null, editing: false)!;
        var repairCost = box.Figures.ToList().FindIndex(row => row.Key == OriginalReportFields.RepairCostIncVat);
        Assert.Null(box.Figures[repairCost].Text);
        Assert.Equal(
            ("Contract repair", "£8,250.00"), (box.Figures[repairCost + 1].Label, box.Figures[repairCost + 1].Text));

        Assert.DoesNotContain(
            OriginalReportBoxView.Of([Connexus], null, null, editing: false)!.Figures,
            row => row.Key == OriginalReportFields.ContractRepair);
        Assert.NotNull(Assert.Single(
            OriginalReportBoxView.Of([Connexus], null, null, editing: true)!.Figures,
            row => row.Key == OriginalReportFields.ContractRepair).Editor);
    }

    /// <summary>
    /// Every value staff may change has its control while editing; the repair
    /// duration, the guide and our own report have none.
    /// </summary>
    [Fact]
    public void OnlyAMarkedReportsOwnValuesAreEdited()
    {
        var editing = OriginalReportBoxView.Of([Laird], Ours, Second.ToString("D"), editing: true)!;
        Assert.True(editing.IsEditable);
        Assert.Equal(
            OriginalReportFields.Definitions.Values
                .Where(field => field.IsEditable)
                .Select(field => field.Path)
                .Order(StringComparer.Ordinal),
            editing.Figures.Concat(editing.More)
                .SelectMany(row => new[] { row, row.Unit })
                .Where(row => row?.Editor is not null)
                .Select(row => row!.Key)
                .Order(StringComparer.Ordinal));

        var ours = OriginalReportBoxView.Of([Laird], Ours, null, editing: true)!;
        Assert.False(ours.IsEditable);
        Assert.DoesNotContain(ours.Figures.Concat(ours.More), row => row.Editor is not null);
    }

    /// <summary>
    /// A marked report's mileage is edited with its own unit, miles where the
    /// report states none; read, the unit is in the figure.
    /// </summary>
    [Fact]
    public void AMarkedReportsMileageIsEditedWithItsUnit()
    {
        Assert.Equal(("kilometres", "Kilometres"), Unit(Laird, editing: true));
        Assert.Equal(("miles", "Miles"), Unit(Connexus, editing: true));
        Assert.Null(Unit(Laird, editing: false));

        static (string?, string?)? Unit(MarkedOriginalReport report, bool editing) =>
            Assert.Single(
                OriginalReportBoxView.Of([report], null, null, editing)!.Figures,
                row => row.Key == OriginalReportFields.Mileage).Unit is { } unit
                    ? (unit.Value, unit.Text)
                    : null;
    }

    /// <summary>
    /// The unit is saved with a mileage, never alone, and a typed mileage takes
    /// the unit shown beside it, so a later reading cannot give it another.
    /// </summary>
    [Theory]
    [InlineData("", "", "kilometres", null, null)]
    [InlineData("", "30500", "kilometres", "30500", "kilometres")]
    [InlineData("", "30500", "miles", "30500", "miles")]
    [InlineData("30500", "30500", "kilometres", null, "kilometres")]
    public async Task AReportsMileageUnitIsSavedWithItsMileage(
        string openedMileage, string mileage, string unit, string? savedMileage, string? savedUnit)
    {
        var store = Case();
        using var workspace = await EnterEditModeAsync(store, services =>
        {
            Reports(services);
            Substitute<ISaveCaseWorkspace>(services, store);
        });

        using var saved = await SaveAsync(
            workspace,
            ("originalReportId", First.ToString("D")),
            (CaseWorkspaceLabels.OriginalReportBox.OpenedName(OriginalReportFields.Mileage), openedMileage),
            (CaseWorkspaceLabels.OriginalReportBox.FormName(OriginalReportFields.Mileage), mileage),
            (CaseWorkspaceLabels.OriginalReportBox.OpenedName(OriginalReportFields.MileageUnit), "miles"),
            (CaseWorkspaceLabels.OriginalReportBox.FormName(OriginalReportFields.MileageUnit), unit));

        AssertPrg(saved, store.CaseId);
        var values = Assert.Single(store.Saves).OriginalReport?.Values;
        Assert.Equal(savedUnit is null, values is null);
        Assert.Equal(savedMileage, values?.GetValueOrDefault(OriginalReportFields.Mileage));
        Assert.Equal(savedUnit, values?.GetValueOrDefault(OriginalReportFields.MileageUnit));
    }

    /// <summary>
    /// The section fragment draws the report the address names, and its
    /// values are edited by the holder of the edit lease only.
    /// </summary>
    [Fact]
    public async Task TheFragmentDrawsTheChosenReportForItsReader()
    {
        var store = Case();
        using var workspace = await EnterEditModeAsync(store, Reports);
        var path = $"/Cases/{store.CaseId:D}/Section?section=original-report&original={Second:D}";

        var reading = WebUtility.HtmlDecode(await GetHtmlAsync(workspace.Client, path));
        Assert.Contains($"data-original-report-shown=\"{Second:D}\"", reading, StringComparison.Ordinal);
        Assert.Contains("£5,000.00", reading, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"originalReportId\"", reading, StringComparison.Ordinal);

        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("X-Pegasus-Edit-Lease", store.LeaseToken);
        using var response = await workspace.Client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var editing = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Contains(
            $"<input type=\"hidden\" name=\"originalReportId\" form=\"case-edit-form\" value=\"{Second:D}\" />",
            editing,
            StringComparison.Ordinal);
        Assert.Contains(
            $"name=\"{CaseWorkspaceLabels.OriginalReportBox.FormName(OriginalReportFields.EngineersValue)}\"",
            editing,
            StringComparison.Ordinal);
        Assert.Matches("data-typed-with=\"f-original-report-mileage\"[\\s\\S]*?value=\"kilometres\" selected", editing);
    }

    /// <summary>
    /// An act answered in place repeats the shown report in a header, and the
    /// page drawn for it stays on that report.
    /// </summary>
    [Fact]
    public async Task ThePageKeepsTheReportAnActInPlaceNames()
    {
        var store = Case();
        var data = (await store.GetAsync(store.CaseId, CaseWorkSelector.Current, CancellationToken.None))!;
        var missing = new CaseReadinessEvaluation(
            [CaseReadiness.Items.Single(item => item.Key == CaseReadinessItemKey.Images)], "test", 1);
        store.DataOverride = data with { Completeness = data.Completeness with { Evaluation = missing } };
        using var workspace = await EnterEditModeAsync(store, Reports);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/Cases/{store.CaseId:D}");
        request.Headers.Add("X-Pegasus-Original-Report", Second.ToString("D"));

        using var response = await workspace.Client.SendAsync(request);

        response.EnsureSuccessStatusCode();
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains($"data-original-report-shown=\"{Second:D}\"", html, StringComparison.Ordinal);
        // The record's own links keep the choice.
        Assert.Matches($"<a class=\"section-link\"[^>]*original={Second:D}", html);
        Assert.Matches($"<a class=\"blocker-name\"[^>]*original={Second:D}[^>]*>Images incomplete</a>", html);
    }

    /// <summary>
    /// A save names the report and the values staff changed, with what each
    /// opened on; a box as it opened is no part of the save.
    /// </summary>
    [Fact]
    public async Task ASaveTakesTheBoxsChangedValuesOnly()
    {
        var store = Case();
        using var workspace = await EnterEditModeAsync(store, services =>
        {
            Reports(services);
            Substitute<ISaveCaseWorkspace>(services, store);
        });

        using var changed = await SaveAsync(
            workspace,
            ("originalReportId", Second.ToString("D")),
            (CaseWorkspaceLabels.OriginalReportBox.OpenedName(OriginalReportFields.EngineersValue), "5000.00"),
            (CaseWorkspaceLabels.OriginalReportBox.FormName(OriginalReportFields.EngineersValue), "5200"),
            (CaseWorkspaceLabels.OriginalReportBox.OpenedName(OriginalReportFields.LabourRate), string.Empty),
            (CaseWorkspaceLabels.OriginalReportBox.FormName(OriginalReportFields.LabourRate), string.Empty));

        AssertPrg(changed, store.CaseId);
        var report = Assert.Single(store.Saves).OriginalReport;
        Assert.NotNull(report);
        Assert.Equal(Second, report.OccurrenceId);
        var value = Assert.Single(report.Values);
        Assert.Equal((OriginalReportFields.EngineersValue, "5200"), (value.Key, value.Value));
    }

    /// <summary>
    /// Any Case's document can be marked; one that is marked already offers
    /// nothing, and so does a page that is not being edited.
    /// </summary>
    [Fact]
    public async Task EveryUnmarkedDocumentOffersMarkWhileEditing()
    {
        var store = Case();
        using var workspace = await EnterEditModeAsync(store, Reports);

        var files = await GetHtmlAsync(workspace.Client, $"/Cases/{store.CaseId:D}?section=files");

        Assert.Single(Regex.Matches(files, Regex.Escape($">{OperatorLabels.MarkAsOriginalReport}</button>")));
    }

    private static RecordingCaseDetailsStore Case() => new()
    {
        SummaryCaseType = CaseType.Inspection,
        State = CaseLifecycleState.NotReady,
        CaseState = CaseLifecycleState.NotReady,
        CaseDocuments =
        [
            Document(First, Guid.NewGuid(), "connexus.pdf", "application/pdf", DocumentSemanticRole.AuditReport),
            Document(Second, Guid.NewGuid(), "laird.pdf", "application/pdf", DocumentSemanticRole.AuditReport),
            Document(Guid.NewGuid(), Guid.NewGuid(), "letter.pdf", "application/pdf")
        ]
    };

    private static void Reports(IServiceCollection services) =>
        Substitute<IMarkedOriginalReportQueries>(services, new FixedReports());

    private static MarkedOriginalReport Report(
        Guid occurrenceId, string fileName, params (string Path, string Value)[] values) =>
        new(
            occurrenceId,
            fileName,
            OriginalReportReadState.Read,
            values.ToDictionary(value => value.Path, value => value.Value, StringComparer.Ordinal),
            []);

    private static string? Text(OriginalReportBoxView box, string key) =>
        Assert.Single(box.Figures.Concat(box.More), row => row.Key == key).Text;

    private static Task<HttpResponseMessage> SaveAsync(
        LeasedWorkspace workspace, params (string Name, string Value)[] fields) =>
        workspace.Client.PostAsync(
            $"/Cases/{workspace.Store.CaseId:D}?handler=Save",
            Form(
                workspace.AntiforgeryToken,
                [
                    ("id", workspace.Store.CaseId.ToString("D")),
                    ("expectedVersion", workspace.Store.CaseVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    ("operationKey", Guid.NewGuid().ToString("N")),
                    ("editLeaseToken", workspace.Store.LeaseToken),
                    .. fields
                ]));

    private sealed class FixedReports : IMarkedOriginalReportQueries
    {
        public Task<IReadOnlyList<MarkedOriginalReport>> ListAsync(Guid caseId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MarkedOriginalReport>>([Connexus, Laird]);
    }
}
