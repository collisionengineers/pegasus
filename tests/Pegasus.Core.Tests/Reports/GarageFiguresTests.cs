using Pegasus.Core.Assessment;
using Pegasus.Core.Identity;
using Pegasus.Core.Reports;

namespace Pegasus.Core.Tests.Reports;

/// <summary>The garage figures: a generated report's parts and repair cost, set out for the garage.</summary>
public sealed class GarageFiguresTests
{
    private static readonly DateTimeOffset RecordedAtUtc = new(2026, 12, 22, 9, 0, 0, TimeSpan.Zero);

    /// <summary>The operator's sample of 29 December 2026, to the penny.</summary>
    [Fact]
    public void TheSamplePrintsItsPartsAndTheReportsRepairCost()
    {
        var figures = GarageFiguresSnapshot.For(Generation(Sample()), " Exclusive Repair Network ");

        Assert.Equal("Exclusive Repair Network", figures.Garage);
        Assert.Equal(
            [
                new GarageFiguresPart(1, "L/FASTENING CLIP", 2.86m),
                new GarageFiguresPart(1, "L/FASTENING CLIP", 2.86m),
                new GarageFiguresPart(1, "L/DOOR MIRROR", 342.50m),
                new GarageFiguresPart(1, "L/DOOR MIRROR HSG", 118.74m),
                new GarageFiguresPart(1, "CVR", 31.62m),
                new GarageFiguresPart(1, "NUTS *6", 9.00m),
                new GarageFiguresPart(1, "Sundry Parts", 17.00m),
            ],
            figures.Parts);
        Assert.Equal([new ReportCostRow("Total Parts", "£524.58", ReportCostRowKind.Total)], figures.PartsSums);
        Assert.Equal(
            ["17.60", "£108.06", "£1,901.86", "£524.58", "£571.02", "£1,237.30", "£4,234.76", "£846.95", "£5,081.71"],
            AssessmentReportWording.RepairCosts(figures.Report.Costs).Select(row => row.Value));
        Assert.Equal(["Make", "Registration", "Model", "VIN"], figures.Vehicle.Select(row => row.Label));
        Assert.Equal(["Date:", "Our Ref:"], figures.References.Select(row => row.Label));
    }

    /// <summary>
    /// A parts discount and the parts' share of an overall one print as one
    /// row, so the parts listed come to the Parts figure the report printed.
    /// </summary>
    [Theory]
    [InlineData(0.10, 0.0, "-£52.46", "£472.12")]
    [InlineData(0.0, 0.05, "-£26.23", "£498.35")]
    public void ADiscountIsShownBetweenThePartsAndTheirTotal(
        double parts, double overall, string discount, string total)
    {
        var sample = Sample();
        var figures = GarageFiguresSnapshot.For(
            Generation(sample with
            {
                Details = sample.Details with { Discounts = new((decimal)parts, 0m, 0m, (decimal)overall) },
            }),
            garage: null);

        Assert.Equal(
            [
                new ReportCostRow("Parts Discount", discount, ReportCostRowKind.Subtotal),
                new ReportCostRow("Total Parts", total, ReportCostRowKind.Total),
            ],
            figures.PartsSums);
        Assert.Equal(total, AssessmentReportWording.Money(figures.Report.Costs.Printed.Parts));
    }

    [Fact]
    public void AnAmountIsTheUnitPriceTimesItsQuantityAndAnUnpricedPartHasNone()
    {
        var sample = Sample();
        var figures = GarageFiguresSnapshot.For(
            Generation(sample with
            {
                Lines =
                [
                    Line(1, "new_part", "Clip") with { Price = 2.50m, Quantity = 6 },
                    Line(2, "new_part", "Bracket") with { Unpriced = true },
                ],
            }),
            garage: "  ");

        Assert.Null(figures.Garage);
        Assert.Equal([new GarageFiguresPart(6, "Clip", 15.00m), new GarageFiguresPart(1, "Bracket", null)], figures.Parts);
    }

    [Fact]
    public void PartsThatDoNotComeToTheReportsFigureAreRefused()
    {
        var sample = Sample();
        var generation = Generation(sample) with
        {
            CurrentEstimate = sample with { Lines = [.. sample.Lines.Skip(1)] },
        };

        var refusal = Assert.Throws<ReportRenderRejectedException>(
            () => GarageFiguresSnapshot.For(generation, "Exclusive Repair Network"));

        Assert.Equal("The garage figures could not be generated.", refusal.Message);
    }

    private static CaseReportGenerationSnapshot Generation(RepairSpecificationVersion estimate)
    {
        var report = AssessmentReportRenderingTests.Snapshot(AssessmentReportOutcome.Repairable) with
        {
            Costs = ReportRepairCosts.For(estimate),
        };
        return new(
            estimate.CaseId, 4, report.OurReference, "operation-1", CaseReportActor.None, RecordedAtUtc,
            Guid.NewGuid(), new string('e', 64), "image/png",
            estimate.SpecificationId, estimate.Version, report.Costs, 5_000m, null,
            CaseReportContentSwitches.None, ReportGuideSources.None,
            report.ReportDate, 120m, ["Engineering assessment"], [], [],
            AssessmentReportContract.TemplateVersion, "fake", report)
        {
            CurrentEstimate = estimate,
        };
    }

    private static RepairSpecificationVersion Sample() => new(
        Guid.NewGuid(), Guid.NewGuid(), 1, RepairSpecificationState.Draft,
        new(RepairSpecificationSourceRoute.Manual, null, null, null),
        [
            Line(1, "new_part", "L/FASTENING CLIP") with { Price = 2.86m },
            Line(2, "new_part", "L/FASTENING CLIP") with { Price = 2.86m },
            Line(3, "new_part", "L/DOOR MIRROR") with { Price = 342.50m },
            Line(4, "new_part", "L/DOOR MIRROR HSG") with { Price = 118.74m },
            Line(5, "new_part", "CVR") with { Price = 31.62m },
            Line(6, "new_part", "NUTS *6") with { Price = 9.00m },
            Line(7, "repair", "L/Door") with { WorkUnits = 12.60m },
            Line(8, "paint_repair", "L/Door paint") with { PaintWorkUnits = 5.00m, Materials = 571.02m },
            Line(9, "specialist_fixed", "Specialist") with { Price = 1_237.30m },
            Line(10, "new_part", "Sundry Parts") with { Price = 17.00m },
        ],
        "engineer-1", RecordedAtUtc,
        new EstimateDetails("Repairer", 108.06m, null, 20m, Vat: EstimateVatPolicy.For(RepairerVatStatus.Registered)),
        IsCurrent: true);

    private static CaseEstimateLineRecord Line(int position, string type, string description) => new(
        Guid.NewGuid(), position, type, null, description, null, null, false, null, null, null, null,
        ActorKind.Staff, "engineer-1", RecordedAtUtc, Quantity: 1);
}
