using Pegasus.Core.Reports;
using QuestPDF.Fluent;
using QuestPDF.Infrastructure;
using static Pegasus.Infrastructure.Reports.ReportChrome;

namespace Pegasus.Infrastructure.Reports;

/// <summary>
/// The garage figures, on the report's own page: the garage and the
/// references, the vehicle, then the parts beside the report's repair cost
/// table. A long parts list runs on with its heading repeated.
/// </summary>
internal static class GarageFiguresLayout
{
    // The two tables across the 165.77 mm body, in millimetres.
    private const float PartsWidth = 92.7f;
    private const float CostWidth = 69.2f;
    private const float QuantityWidth = 13f;
    private const float AmountWidth = 23.5f;

    internal static Document Compose(GarageFiguresSnapshot snapshot, PageCountProbe pageCount) =>
        Document.Create(document => document.Page(page => Page(
            page,
            ReportResources.Logo(),
            AssessmentReportWording.CompanyBlock(feeNote: false),
            AssessmentReportWording.Footer(snapshot.Report, feeNote: false),
            pageCount,
            ReportBodyTop,
            column =>
            {
                Title(column, GarageFiguresSnapshot.Title, italic: true, ReportTitle);
                AddresseeBand(
                    column,
                    ReportTitle.Beneath,
                    GarageFiguresSnapshot.GarageLabel,
                    snapshot.Garage is { } garage ? [garage] : [],
                    snapshot.References);
                Section(column, AssessmentReportWording.VehicleDetailsHeading, ReportRhythm, opensPage: false, Brand, section =>
                    LabelGrid(section.Item(), TableSize, (20, 30), (20, 30), snapshot.Vehicle));
                Gap(column, TableGap);
                column.Item().Row(row =>
                {
                    PartsTable(
                        row.ConstantItem(PartsWidth, Unit.Millimetre),
                        QuantityWidth,
                        AmountWidth,
                        [
                            GarageFiguresSnapshot.QuantityHeading,
                            GarageFiguresSnapshot.PartsHeading,
                            AssessmentReportWording.AmountHeading,
                        ],
                        snapshot.Parts,
                        snapshot.PartsSums);
                    row.RelativeItem();
                    // Once only: a table's header is drawn again on every page
                    // its row runs on to, and the parts can run on for pages.
                    MoneyTable(
                        row.ConstantItem(CostWidth, Unit.Millimetre).ShowOnce(),
                        null,
                        AmountWidth,
                        AssessmentReportWording.RepairCostHeading,
                        AssessmentReportWording.AmountHeading,
                        AssessmentReportWording.RepairCosts(snapshot.Report.Costs));
                });
            })));
}
