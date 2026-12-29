using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;
using Pegasus.IntegrationTests.Reports;

using static Pegasus.IntegrationTests.CaseWebTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The Report section's read-only statement of truth agrees with the report:
/// a report that leaves its statement page out draws no statement block.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class CaseReportStatementWebTests
{
    [Theory]
    [InlineData(ReportCourtParts.StatementPage, false)]
    [InlineData(ReportCourtParts.FaoTheCourt, true)]
    public async Task TheStatementBlockIsDrawnOnlyForAReportThatPrintsItsPage(
        ReportCourtParts omitted, bool drawn)
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportPreparation,
            CaseState = CaseLifecycleState.ReportPreparation
        };
        // The ready fixture's recorded outcome is repairable.
        var input = AssessmentReportDraftWebTests.ReadyInput(store.CaseId) with
        {
            CourtPartsOmissions = CourtPartsOmissions.Starting with { Repairable = omitted },
            IsPrimaryOfAuditedCase = true
        };
        using var baseFactory = IntakeWebApplicationFactory.WithoutDatabase();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                Substitute<IGetCaseEditBasis>(services, store);
                Substitute<IGetCasePageFrame>(services, store);
                Substitute<IGetCaseVehicleSection>(services, store);
                Substitute<IGetCaseValuationSection>(services, store);
                Substitute<IGetCaseNotesSection>(services, store);
                Substitute<IGetCaseFilesSection>(services, store);
                Substitute<IGetAssessmentWorkspace>(services, store);
                Substitute<IGetAssessmentAccess>(services, new FakeGetAssessmentAccess(canOpen: true));
                Substitute<ICaseReportSnapshotSource>(
                    services, new AssessmentReportDraftWebTests.FakeProjectionSource(input));
            }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        var html = await GetHtmlAsync(client, $"/Cases/{store.CaseId:D}?section=report");

        // The rest of Report wording and its settings stand either way.
        Assert.Contains("data-report-wording", html, StringComparison.Ordinal);
        Assert.Equal(drawn, html.Contains("data-wording-block=\"statement-of-truth\"", StringComparison.Ordinal));
        Assert.Equal(drawn, html.Contains(AssessmentReportContract.StatementOfTruth1, StringComparison.Ordinal));
    }
}
