using System.Net;
using Pegasus.Core.Cases;
using Pegasus.Core.Workflow;

using static Pegasus.IntegrationTests.CaseWebTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// A query button that shows always opens: no query action takes a lease, so
/// each query dialog is drawn under the rule its own button uses, with a
/// colleague editing the Case or with the Case closed.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class CaseQueryDialogWebTests
{
    private static readonly DateTimeOffset RaisedAtUtc = new(2031, 5, 6, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ASentCaseAColleagueHoldsDrawsEveryQueryDialog()
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.ReportSent,
            LeaseHolder = "colleague-staff-id",
            HasOpenQuery = true,
            Queries = [StaffQuery(closedAs: null)]
        };

        var html = WebUtility.HtmlDecode(await ReadCaseAsync(store, section: "queries"));

        AssertButtonOpensDialog(html, "case-log-query-dialog");
        AssertButtonOpensDialog(html, "case-query-category-dialog");
        AssertButtonOpensDialog(html, "case-assign-query-dialog");
        // Its button is on a Correspondence row, which this Case has none of.
        Assert.Contains("data-dialog=\"case-open-query-dialog\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AClosedCaseDrawsTheDialogOfItsCategoryButton()
    {
        var store = new RecordingCaseDetailsStore
        {
            State = CaseLifecycleState.PrincipalCancelled,
            Queries = [StaffQuery(CaseQueryClosure.Resolved)]
        };

        var html = WebUtility.HtmlDecode(await ReadCaseAsync(store, section: "queries"));

        AssertButtonOpensDialog(html, "case-query-category-dialog");
        // A query is logged only on a sent Case, so neither the button nor its dialog is drawn.
        Assert.DoesNotContain("case-log-query-dialog", html, StringComparison.Ordinal);
    }

    private static void AssertButtonOpensDialog(string html, string dialog)
    {
        Assert.Contains($"data-dialog-open=\"{dialog}\"", html, StringComparison.Ordinal);
        Assert.Contains($"data-dialog=\"{dialog}\"", html, StringComparison.Ordinal);
    }

    private static CaseQueryItem StaffQuery(CaseQueryClosure? closedAs) => new(
        Guid.NewGuid(),
        CaseQuerySource.Staff,
        CaseQueryChannel.Phone,
        "Repairer asked for the labour rate",
        null,
        RaisedAtUtc,
        "Staff",
        "Sam Staff",
        closedAs,
        closedAs is null ? null : RaisedAtUtc.AddHours(1),
        closedAs is null ? null : "Staff",
        closedAs is null ? null : "Pat Resolver",
        CaseQueryCategoryType.TpiQuery,
        CaseQueryCategory.RepairCosts);
}
