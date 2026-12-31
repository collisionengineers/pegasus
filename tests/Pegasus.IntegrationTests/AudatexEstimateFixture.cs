using System.Globalization;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The one synthetic Audatex-shaped fixture, shared by the parser
/// tests and the assessment-page import tests. Built in-test with PdfPig's
/// writer; no real estimate is committed.
/// </summary>
internal static class AudatexEstimateFixture
{
    /// <summary>
    /// A synthetic Audatex-shaped report: labour and paint tables whose work
    /// units print one point below their description rows, a parts table with
    /// a priced and an unpriced row, an extras table with inline prices, and
    /// the document's own section totals. Each LABOUR and PAINT WORK heading
    /// prints its time basis unless that basis is null; a materials total
    /// prints a MATERIAL COST section. A Specialist labour row prints when
    /// asked, and each parts footer row ("Deduction from RRP", "Sundry
    /// Parts", "Total Parts") prints under the Sub Total when it is given; by
    /// default there is none, as on an older report. A joined asterisk prints
    /// the REPAIR WING work units as one word, "12.0*". A header prints above
    /// the assessment number as page one names the company that produced the
    /// report, and a VIN and odometer print as the vehicle details do, their
    /// values at x 159 beside the Model Specs column at x 298; a second VIN
    /// prints as a later page's vehicle data does. Each heading prints its
    /// price per hour after its time basis unless that price is null. With
    /// no paint column heading the paint rows cannot be placed in columns.
    /// A Calculation block prints when <paramref name="calculationPaintMaterials"/>
    /// is given, mirroring either a fixed-cost report's "Paint Material Costs"
    /// + "Fixed" rows or a standard report's "Total Paint/Material" row.
    /// <paramref name="calculation"/> adds the block's totals under it: Total
    /// Labour, Total Parts, the Additional Costs list indented under its
    /// heading, and the Grand Total, VAT and Grand Total Incl VAT rows. The
    /// block prints the real reports' geometry: an indented row's amount on
    /// its own baseline 1.2 points below its label, a margin row's on its
    /// label's baseline. <paramref name="labourIncludes"/> prints further
    /// continuation rows under REPAIR WING, as an operation's "INCLUDES:"
    /// list does on a real report; up to seven fit above the section total,
    /// at a closer pitch than a real report prints.
    /// </summary>
    internal static byte[] Build(
        string partsSubTotal = "£620.20",
        string labourTotalWorkUnits = "21.0",
        bool extraOrphanAmount = false,
        bool includeIdentity = true,
        int? labourUnitsPerHour = 10,
        int? paintUnitsPerHour = 10,
        string? paintMaterials = null,
        bool specialistLabour = false,
        string pricedPart = "£620.20",
        (string Percent, string Amount)? partsDeduction = null,
        string? partsSundry = null,
        string? partsTotal = null,
        bool joinedAsterisk = false,
        string? header = null,
        string? vin = null,
        string? odometer = null,
        string? secondVin = null,
        string? labourPrice = "£80.00",
        string? paintPrice = "£80.00",
        bool paintColumnHeading = true,
        (string Label, string Amount, bool FixedRow)? calculationPaintMaterials = null,
        AudatexCalculationRows? calculation = null,
        double? splitSpecialistDigitOffset = null,
        IReadOnlyList<string>? labourIncludes = null)
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);
        void Text(double x, double y, string text) =>
            page.AddText(text, 9, new PdfPoint(x, y), font);

        if (includeIdentity)
        {
            Text(20, 700, "Assessment Number:");
            Text(167, 700, "TEST01");
            Text(20, 688, "Version:");
            Text(80, 688, "V1/1");
        }
        if (header is not null)
        {
            Text(150, 790, header);
            Text(150, 778, "1 TEST ROAD");
        }
        void VehicleRow(double y, string label, string? value, string specs)
        {
            Text(20, y, label);
            if (value is not null)
            {
                Text(159, y, value);
            }
            Text(298, y, specs);
        }
        if (vin is not null)
        {
            VehicleRow(680, "VIN Number:", vin.Length == 0 ? null : vin, "WING EXTENSION");
        }
        if (odometer is not null)
        {
            VehicleRow(674, "Odometer:", odometer, "4 SPEAKER");
        }
        if (secondVin is not null)
        {
            VehicleRow(668, "VIN Number:", secondVin, "Type:");
        }

        // LABOUR: guide + description rows with the work-unit value on its
        // own baseline 1pt below, a continuation row, and the printed total.
        Text(20, 660, "LABOUR");
        if (labourUnitsPerHour is { } labourBasis)
        {
            Text(291, 660, $"Time Basis {labourBasis} WU = 1 HR.{PricePerHour(labourPrice)}");
        }
        Text(20, 648, "Number");
        Text(159, 648, "Description");
        Text(485, 648, "Work");
        Text(518, 648, "Units");
        Text(20, 636, "12 34 567");
        Text(159, 636, "R + R FRONT BUMPER");
        Text(522, 635, "9.0");
        Text(20, 624, "0742");
        Text(159, 624, "REPAIR WING");
        Text(522, 623, joinedAsterisk ? "12.0*" : "12.0");
        if (extraOrphanAmount)
        {
            Text(522, 621.5, "3.0");
        }
        Text(159, 612, "(TRIM REMOVED)");
        for (var index = 0; index < (labourIncludes?.Count ?? 0); index++)
        {
            Text(159, 610.5 - (index * 1.5), labourIncludes![index]);
        }
        if (specialistLabour)
        {
            Text(20, 606, "1000");
            Text(159, 606, "Specialist QC AND ROAD TEST");
            Text(547, 606, "*");
            Text(522, 605, "12.0");
        }
        Text(259, 600, "Total");
        Text(291, 600, "Work");
        Text(324, 600, "Units");
        Text(515, 600, labourTotalWorkUnits);

        Text(20, 580, "PAINT WORK");
        if (paintUnitsPerHour is { } paintBasis)
        {
            Text(291, 580, $"Time Basis {paintBasis} WU = 1 HR.{PricePerHour(paintPrice)}");
        }
        if (paintColumnHeading)
        {
            Text(20, 568, "Number");
            Text(159, 568, "Description");
            Text(485, 568, "Work");
            Text(518, 568, "Units");
        }
        Text(20, 556, "283");
        Text(159, 556, "FRONT BUMPER NEW PART PAINT");
        Text(522, 555, "16.2");
        Text(259, 544, "Total");
        Text(291, 544, "Work");
        Text(324, 544, "Units");
        Text(515, 544, "16.2");

        if (paintMaterials is not null)
        {
            Text(20, 536, "MATERIAL COST - PAINT");
            Text(103, 528, "Total Paint And Material Cost");
            Text(501, 528, paintMaterials);
        }

        Text(20, 520, "PARTS");
        Text(20, 508, "Guide");
        Text(56, 508, "No.");
        Text(103, 508, "Description");
        Text(242, 508, "Part");
        Text(269, 508, "Number");
        Text(353, 508, "Bet.");
        Text(519, 508, "Price");
        Text(20, 496, "283");
        Text(103, 496, "FRONT BUMPER");
        Text(242, 496, "51 11 8 067");
        Text(353, 496, "0%");
        Text(501, 495, pricedPart);
        Text(20, 484, "431");
        Text(103, 484, "GRILLE BADGE");
        Text(242, 484, "51 76 7");
        Text(353, 484, "0%");
        Text(214, 472, "Sub");
        Text(239, 472, "Total");
        Text(490, 472, partsSubTotal);

        // The parts footer: each label shares its baseline with its amount,
        // as on the real reports.
        if (partsDeduction is { } deduction)
        {
            Text(214, 466, "Deduction from RRP");
            Text(352, 466, $"({deduction.Percent} %)");
            Text(501, 466, deduction.Amount);
        }
        if (partsSundry is not null)
        {
            Text(214, 461, "Sundry Parts");
            Text(508, 461, partsSundry);
        }
        if (partsTotal is not null)
        {
            Text(352, 456, "Total Parts");
            Text(490, 456, partsTotal);
        }

        Text(20, 450, "Extras");
        Text(103, 438, "Description");
        Text(325, 438, "Betterment");
        Text(519, 438, "Price");
        Text(103, 426, "4 WHEEL ALIGNMENT");
        Text(214, 426, "Specialist");
        Text(325, 426, "0%");
        // Inline: the Extras value shares its description's baseline, so a
        // joined "*" reaches ParseLineValue through ReadLineRow.
        Text(510, 426, joinedAsterisk ? "£110.00*" : "£110.00");
        Text(325, 414, "Total");
        Text(357, 414, "Extras");
        Text(501, 414, "£110.00");

        if (calculationPaintMaterials is not null || calculation is not null)
        {
            // As on the real reports, an indented row prints its amount on its
            // own baseline about a point below the label; a row at the margin
            // shares its baseline with its amount.
            Text(20, 390, "Calculation");
            Text(20, 378, "Labour");
            Text(159, 366, "Total Panel/Mechanical");
            Text(379, 364.8, "£168.00");
            Text(159, 354, "Total Paintwork");
            Text(390, 352.8, "£129.60");
            if (calculationPaintMaterials is { } calcPaint)
            {
                Text(20, 342, calcPaint.Label);
                Text(490, 342, calcPaint.Amount);
                if (calcPaint.FixedRow)
                {
                    Text(20, 330, "Fixed");
                }
            }
            var y = 318d;
            void CalculationRow(double x, string label, string? amount)
            {
                Text(x, y, label);
                if (amount is not null && x > 40)
                {
                    Text(369, y - 1.2, amount);
                }
                else if (amount is not null)
                {
                    Text(490, y, amount);
                }
                y -= 12;
            }
            if (calculation is { } calc)
            {
                CalculationRow(20, "Total Labour", calc.TotalLabour);
                CalculationRow(20, "Total Parts", calc.TotalParts);
                if (calc.AdditionalCosts.Count > 0)
                {
                    CalculationRow(20, "Additional Costs", null);
                    foreach (var (itemLabel, itemAmount) in calc.AdditionalCosts)
                    {
                        if (itemLabel == "Cost of Specialist" && splitSpecialistDigitOffset is { } offset)
                        {
                            Text(159, y, itemLabel);
                            Text(369, y - 1.2, itemAmount[..^1]);
                            Text(369 + offset, y - 13.2, itemAmount[^1..]);
                            y -= 24;
                        }
                        else
                            CalculationRow(159, itemLabel, itemAmount);
                    }
                }
                if (calc.TotalAdditionalCosts is not null)
                {
                    CalculationRow(20, "Total Additional Costs", calc.TotalAdditionalCosts);
                }
                if (calc.GrandTotalExclVat is not null)
                {
                    CalculationRow(20, "Grand Total Excl VAT", calc.GrandTotalExclVat);
                }
                if (calc.Vat is not null)
                {
                    CalculationRow(159, calc.VatLabel, calc.Vat);
                }
                if (calc.GrandTotalInclVat is not null)
                {
                    CalculationRow(20, "Grand Total Incl VAT", calc.GrandTotalInclVat);
                }
            }
            Text(20, y, "Assessment Notes");
        }

        Text(20, 22, "Audatex System Using Manufacturer Times");

        return builder.Build();
    }

    /// <summary>
    /// A synthetic Audatex invoice form, with the real print's geometry and
    /// invented names. Each of its three pages prints the same furniture: a
    /// header block (company, address, "Invoice") ending at the "Claim
    /// Reference: ... Created: ..." row just under the body's top line, and
    /// the footer. Page one prints the registration and the Calculation
    /// block: "Total Panel/Mechanical" and "Total Paintwork" at x 215 share
    /// their amount's baseline, and every other total prints its amount alone
    /// about a point above its label at x 21. The LABOUR and PAINT WORK
    /// headings print their time basis with "WU=1" as one word and no price;
    /// LABOUR runs onto page two. The PAINT WORK column heading prints the
    /// paint type where "Description" stands, or nothing at all when
    /// <paramref name="paintColumnHeading"/> is false. PARTS prints its
    /// footer; EXTRAS opens at the foot of page two, and its rows and its
    /// "Total Extras", the amount above the label, print on page three. A
    /// null claim reference prints the row without one.
    /// </summary>
    internal static byte[] BuildInvoiceForm(
        string? claimReference = "QX000123",
        string panelMechanical = "£708.84",
        string paintwork = "£502.10",
        string extrasTotal = "£132.50",
        bool paintColumnHeading = true,
        string additionalCostsTotal = "£132.50",
        string overallDiscount = "£0.00",
        string? grandTotalExclVat = null)
    {
        const string created = "01/12/2026";
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var first = builder.AddPage(PageSize.A4);
        var second = builder.AddPage(PageSize.A4);
        var third = builder.AddPage(PageSize.A4);
        void Text(PdfPageBuilder page, double x, double y, string text) =>
            page.AddText(text, 9, new PdfPoint(x, y), font);

        void Furniture(PdfPageBuilder page, int number)
        {
            Text(page, 205, 807.5, "Sample Accident Repair Centre");
            Text(page, 178, 792.9, "1 Example Court, 10 Test Street");
            Text(page, 228, 778.3, "Testtown, TT1 1TT");
            Text(page, 184, 763.7, "Phone Number(s):0100 000 0000");
            Text(page, 141, 749.1, "Email Address:claims@example.invalid");
            Text(page, 525, 734.5, "Invoice");
            Text(page, 20, 719.9, "Claim");
            Text(page, 62, 719.9, "Reference:");
            if (claimReference is not null)
            {
                Text(page, 138, 719.9, claimReference);
            }
            Text(page, 429, 719.9, "Created:");
            Text(page, 490, 719.9, created);
            Text(page, 20, 20, "Audatex System Using Manufacturer Times");
            Text(page, 474, 15.6, $"INVOICE - PAGE {number} OF 3");
        }

        void TimeBasis(PdfPageBuilder page, double y)
        {
            Text(page, 407, y, "Time");
            Text(page, 438, y, "Basis");
            Text(page, 471, y, "10");
            Text(page, 489, y, "WU=1");
            Text(page, 527, y, "HR.");
        }

        // A work-unit row: its units print on their own baseline just below.
        void WorkRow(PdfPageBuilder page, double y, string? guide, string description, string units)
        {
            if (guide is not null)
            {
                Text(page, 20, y, guide);
            }
            Text(page, 159, y, description);
            Text(page, units.Length > 3 ? 522 : 529, y - 1.2, units);
        }

        void TotalWorkUnits(PdfPageBuilder page, double y, string units)
        {
            Text(page, 259, y, "Total");
            Text(page, 291, y, "Work");
            Text(page, 324, y, "Units");
            Text(page, 522, y, units);
        }

        // A Calculation total whose amount prints alone just above its label.
        void AmountAbove(double y, string label, string amount, double amountX)
        {
            Text(first, amountX, y + 1.3, amount);
            Text(first, 21, y, label);
        }

        Furniture(first, 1);
        Text(first, 20, 630.1, "Vehicle reg :");
        Text(first, 94, 630.1, "AA00AAA");
        Text(first, 20, 603.4, "Calculation");
        Text(first, 490, 603.4, created);
        Text(first, 21, 578.8, "Labour");
        Text(first, 215, 567.9, "Total Panel/Mechanical");
        Text(first, 536, 567.9, panelMechanical);
        Text(first, 215, 556.9, "Total Paintwork");
        Text(first, 536, 556.9, paintwork);
        // The block's totals follow from the labour money and the additional
        // costs given, so a rate test's own figures still add up; a refusal
        // test overrides the Grand Total.
        var totalLabour = Money(panelMechanical) + Money(paintwork);
        var net = totalLabour + 412.36m + 348.80m + Money(additionalCostsTotal) - Money(overallDiscount.TrimStart('-'));
        var vat = decimal.Round(net * 0.2m, 2, MidpointRounding.AwayFromZero);
        AmountAbove(533.8, "Total Labour", Printed(totalLabour), 527);
        AmountAbove(510.7, "Total Paint/Materials Costs", "£412.36", 536);
        AmountAbove(487.6, "Total Parts", "£348.80", 536);
        AmountAbove(464.5, "Total Additional Costs", additionalCostsTotal, 536);
        AmountAbove(441.4, "Overall Discount", overallDiscount, 548);
        AmountAbove(418.3, "Repair Grand Total Excl VAT", Printed(net), 527);
        AmountAbove(395.2, "Grand Total Excl VAT", grandTotalExclVat ?? Printed(net), 527);
        AmountAbove(372.1, "VAT", Printed(vat), 536);
        AmountAbove(349.0, "Grand Total Incl VAT", Printed(net + vat), 527);
        AmountAbove(325.9, "Total Due", Printed(net + vat), 527);
        Text(first, 20, 300, "Repair Information");

        Text(first, 20, 280, "LABOUR");
        TimeBasis(first, 280);
        Text(first, 20, 266, "Repair / Guide");
        Text(first, 20, 254, "Number");
        Text(first, 159, 254, "Description");
        Text(first, 485, 254, "Work");
        Text(first, 518, 254, "Units");
        WorkRow(first, 238, "11 22 33 AAA", "DIAGNOSTIC SCAN", "3.0");
        Text(first, 159, 224, "(BEFORE AND AFTER REPAIR)");
        WorkRow(first, 210, "12 34 56 00", "R + R FRONT BUMPER COVER", "8.0");
        Text(first, 159, 196, "INCLUDES: R + R FOG LAMPS");
        WorkRow(first, 182, "12 34 56 10", "REMOVE AND REFIT FRONT GRILLE", "2.0");
        WorkRow(first, 168, "12 34 57 20", "RENEW FRONT LOWER SPOILER (REMOVED)", "4.0");
        WorkRow(first, 154, "NO NUMBER", "R + R LEFT FRONT INNER BUMPER BRACKET", "1.0");
        WorkRow(first, 140, "3100", "REPAIR FRONT BUMPER", "12.0");
        WorkRow(first, 126, "1000", "CHECK HEADLAMP AIM", "5.0");
        WorkRow(first, 112, "1000", "CHECK AND VALET CAR", "8.0");
        WorkRow(first, 98, "1000", "CHECK AND ROAD TEST", "10.0");

        Furniture(second, 2);
        WorkRow(second, 690, "1000", "CHECK SENSORS PRE REPAIR", "8.0");
        WorkRow(second, 676, "1000", "CHECK SENSORS POST REPAIR", "8.0");
        WorkRow(second, 662, "1000", "CHECK PARKING AID CALIBRATION", "3.0");
        TotalWorkUnits(second, 645, "72.0");

        Text(second, 20, 620, "PAINT WORK");
        TimeBasis(second, 620);
        Text(second, 20, 606, "Repair / Guide");
        if (paintColumnHeading)
        {
            Text(second, 20, 594, "Number");
            Text(second, 159, 594, "TWO COAT METALLIC");
            Text(second, 485, 594, "Work");
            Text(second, 518, 594, "Units");
        }
        WorkRow(second, 580, "3100", "FRONT LOWER SPOILER NEW PART PAINT", "8.0");
        WorkRow(second, 566, "3110", "LEFT FOG LAMP COVER NEW PART PAINT", "3.0");
        WorkRow(second, 552, "3100", "FRONT BUMPER REPAIR PAINT PLASTIC", "14.0");
        WorkRow(second, 538, "1000", "MACHINE POLISH", "2.0");
        WorkRow(second, 524, "1000", "POLISH BONNET SURFACE PAINT", "4.0");
        WorkRow(second, 510, null, "PREPARATION FOR PRE-PAINTING", "20.0");
        TotalWorkUnits(second, 493, "51.0");

        void PartRow(double y, string guide, string description, string partNumber, string price)
        {
            Text(second, 20, y, guide);
            Text(second, 113, y, description);
            Text(second, 267, y, partNumber);
            Text(second, 390, y, "0%");
            Text(second, PriceX(price), y, price);
        }

        Text(second, 20, 470, "PARTS");
        Text(second, 20, 450, "Guide");
        Text(second, 56, 450, "No.");
        Text(second, 113, 450, "Description");
        Text(second, 267, 450, "Part");
        Text(second, 294, 450, "Number");
        Text(second, 390, 450, "Bet.");
        Text(second, 516, 450, "Price");
        PartRow(436, "3100", "FRONT LOWER SPOILER", "1AB 807 061 A GRU", "£188.40");
        PartRow(422, "3105", "FRONT BUMPER GRILLE", "1AB 853 651 B 9B9", "£96.25");
        PartRow(408, "3110", "L/F FOG LAMP COVER", "1AB 853 665", "£24.80");
        PartRow(394, "3120", "L/F INN BUMPER BRKT", "1AB 807 183", "£7.15");
        PartRow(380, "3125", "CTR FRONT BUMPER CLIP", "1AB 807 300 T94", "£2.40");
        PartRow(366, "3130", "FRONT NUMBER PLATE", "1AB 807 285", "£18.00");
        Text(second, 189, 345, "Sub");
        Text(second, 214, 345, "Total");
        Text(second, 501, 345, "£337.00");
        Text(second, 129, 333, "Deduction from RRP");
        Text(second, 353, 333, "(0.00 %)");
        Text(second, 515, 333, "£0.00");
        Text(second, 169, 321, "Sundry Parts");
        Text(second, 353, 321, "(3.5%)");
        Text(second, 508, 321, "£11.80");
        Text(second, 181, 309, "Total Parts");
        Text(second, 501, 309, "£348.80");
        Text(second, 115, 144, "NB - PART NUMBERS TO BE CONFIRMED");

        Text(second, 20, 106, "EXTRAS");
        Text(second, 113, 94, "Description");
        Text(second, 390, 94, "Bet.");
        Text(second, 516, 94, "Price");

        void ExtraRow(double y, string description, string price)
        {
            Text(third, 113, y, description);
            Text(third, PriceX(price), y, price);
        }

        Furniture(third, 3);
        ExtraRow(690, "Compliance Check", "£30.00");
        ExtraRow(676, "Panel Shop Consumables", "£18.50");
        ExtraRow(662, "Repair Data Access", "£40.00");
        ExtraRow(648, "Waste Disposal Charge", "£12.25");
        ExtraRow(634, "Calibration Support", "£22.00");
        ExtraRow(620, "Valet Kit", "£9.75");
        Text(third, 507, 589.3, extrasTotal);
        Text(third, 113, 588, "Total Extras");

        return builder.Build();
    }

    /// <summary>A printed amount ("£1,210.94") as money.</summary>
    internal static decimal Money(string printed) =>
        decimal.Parse(printed.TrimStart('£'), NumberStyles.Number, CultureInfo.InvariantCulture);

    /// <summary>Money as Audatex prints it: "£1,210.94".</summary>
    internal static string Printed(decimal amount) =>
        string.Create(CultureInfo.InvariantCulture, $"£{amount:N2}");

    /// <summary>Where the invoice form prints an inline price: right-aligned, by its length.</summary>
    private static double PriceX(string price) => price.Length switch
    {
        > 6 => 507,
        6 => 512,
        _ => 518,
    };

    /// <summary>A heading's " Price = £80.00/HR", or nothing when the price is null.</summary>
    private static string PricePerHour(string? price) =>
        price is null ? string.Empty : $" Price = {price}/HR";
}

/// <summary>
/// The totals a full report's Calculation block prints under its labour and
/// paint money (<see cref="AudatexEstimateFixture.Build"/>). A null row is
/// not printed.
/// </summary>
internal sealed record AudatexCalculationRows(
    string TotalLabour,
    string TotalParts,
    IReadOnlyList<(string Label, string Amount)> AdditionalCosts,
    string? TotalAdditionalCosts,
    string? GrandTotalExclVat,
    string? Vat,
    string? GrandTotalInclVat,
    string VatLabel = "VAT @ 20 %")
{
    /// <summary>
    /// The rows that add up for the default report: labour £168.00 and paint
    /// £129.60, the given paint and material total, parts £620.20 and the
    /// given Additional Costs rows, with VAT at 20 %.
    /// </summary>
    internal static AudatexCalculationRows For(
        decimal materials, IReadOnlyList<(string Label, string Amount)> additionalCosts)
    {
        const decimal labour = 168.00m + 129.60m;
        const decimal parts = 620.20m;
        var additional = additionalCosts.Sum(item => AudatexEstimateFixture.Money(item.Amount));
        var net = labour + materials + parts + additional;
        var vat = decimal.Round(net * 0.2m, 2, MidpointRounding.AwayFromZero);
        return new(
            AudatexEstimateFixture.Printed(labour),
            AudatexEstimateFixture.Printed(parts),
            additionalCosts,
            AudatexEstimateFixture.Printed(additional),
            AudatexEstimateFixture.Printed(net),
            AudatexEstimateFixture.Printed(vat),
            AudatexEstimateFixture.Printed(net + vat));
    }
}
