using Pegasus.Core.Assessment;
using Pegasus.Infrastructure.Assessment;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The Audatex estimate parser against synthetic PDFs that
/// reproduce the format's real geometry — a numeric column printed on its
/// own baseline one point below the description row, stable per-section
/// column positions, and the document's own printed section totals. The
/// fixtures are built in-test with PdfPig's writer; no real estimate is
/// committed. Money is asserted exactly: a parser that pairs a value with
/// the wrong line fails these tests, and a document whose lines do not add
/// up to its own totals must reject the whole import.
/// </summary>
public sealed class AudatexEstimatePdfParserTests
{
    private readonly PdfEstimateDocumentParser parser = new();

    private ParsedEstimate Parse(ReadOnlyMemory<byte> content)
    {
        var parsed = parser.Parse(content);
        Assert.Equal(RepairSpecificationSourceRoute.AudatexPdf, parsed.Route);
        return parsed;
    }

    [Theory]
    [InlineData("estimate.pdf", "application/octet-stream", true)]
    [InlineData("ESTIMATE.PDF", "", true)]
    [InlineData("estimate.bin", "application/pdf", true)]
    [InlineData("estimate.docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document", false)]
    public void CanParseRecognizesPdfByNameOrMediaType(string fileName, string mediaType, bool expected) =>
        Assert.Equal(expected, parser.CanParse(fileName, mediaType));

    [Fact]
    public void ASliceOfALargerBufferParsesAsTheWholePdfDoes()
    {
        var pdf = AudatexEstimateFixture.Build();
        var padded = new byte[pdf.Length + 64];
        pdf.CopyTo(padded, 32);

        var whole = Parse(pdf);
        var slice = Parse(padded.AsMemory(32, pdf.Length));

        Assert.Equal(whole.SourceVersion, slice.SourceVersion);
        Assert.Equal(whole.Lines.Count, slice.Lines.Count);
        Assert.Equal(whole.Lines.Select(line => line.Price), slice.Lines.Select(line => line.Price));
    }

    [Fact]
    public void ParsesEveryLineWithItsOwnMoney()
    {
        var result = Parse(AudatexEstimateFixture.Build());

        Assert.Equal("TEST01 V1/1", result.SourceVersion);
        Assert.Equal(6, result.Lines.Count);

        var labourOne = result.Lines[0];
        Assert.Equal("rnr", labourOne.Type);
        Assert.Equal("12 34 567", labourOne.GuideCode);
        Assert.Equal("R + R FRONT BUMPER", labourOne.Description);
        Assert.Equal(0.9m, labourOne.WorkUnits);
        Assert.Null(labourOne.Price);

        // The continuation row under this line carries text, never money.
        var labourTwo = result.Lines[1];
        Assert.Equal("repair", labourTwo.Type);
        Assert.Equal("REPAIR WING (TRIM REMOVED)", labourTwo.Description);
        Assert.Equal(1.2m, labourTwo.WorkUnits);

        // Paint time is paint hours, never panel hours.
        var paint = result.Lines[2];
        Assert.Equal("paint_new", paint.Type);
        Assert.Null(paint.WorkUnits);
        Assert.Equal(1.62m, paint.PaintWorkUnits);
        Assert.Null(paint.Materials);

        var pricedPart = result.Lines[3];
        Assert.Equal("new_part", pricedPart.Type);
        Assert.Equal("FRONT BUMPER", pricedPart.Description);
        Assert.Equal(620.20m, pricedPart.Price);
        Assert.Equal("51 11 8 067", pricedPart.PartNumber);
        Assert.Equal("0%", pricedPart.Betterment);
        Assert.False(pricedPart.Unpriced);

        var unpricedPart = result.Lines[4];
        Assert.Equal("GRILLE BADGE", unpricedPart.Description);
        Assert.True(unpricedPart.Unpriced);
        Assert.Null(unpricedPart.Price);

        var specialist = result.Lines[5];
        Assert.Equal("specialist_fixed", specialist.Type);
        Assert.Equal("4 WHEEL ALIGNMENT", specialist.Description);
        Assert.Equal(110.00m, specialist.Price);

        // Every imported line carries the report's own evidence label, and
        // the whole set passes the one shared line normalization.
        Assert.All(result.Lines, line => Assert.Equal("case", line.EvidenceLabel));
        var normalized = AssessmentPolicy.NormalizeRepairSpecificationLines(result.Lines);
        Assert.Equal(result.Lines.Count, normalized.Count);
    }

    /// <summary>
    /// An operation's "INCLUDES:" list prints as continuation rows under its
    /// line and can run past what a Repair Spec line holds. The reader cuts
    /// the description at the line's own limit, so the lines it returns are
    /// lines the import can save; the money and the section total are those
    /// of the uncut report (#3143).
    /// </summary>
    [Fact]
    public void ADescriptionLongerThanALineHoldsIsCutAtTheLinesLimit()
    {
        string[] includes =
        [
            "INCLUDES: REMOVE BUMPER, TAILLAMP, REAR SCREEN,",
            "SIDE WINDOW, BOOTLID HINGE, BOOTLID SEAL,",
            "WHEELHOUSE LINER, PILLAR TRIM, BOOT TRIM,",
            "BOOT COVER, REAR SEAT CUSHION, REAR BACKREST,",
            "ROOF MOULDING, BOOTLID, SILL TRIM, DOOR SEAL,",
            "SEAT BELT, AERIAL AND NAVIGATION UNIT,",
            "DETACH FLOOR CARPET AND WIRING HARNESS",
        ];
        var whole = $"REPAIR WING (TRIM REMOVED) {string.Join(' ', includes)}";
        Assert.True(whole.Length > AssessmentPolicy.MaximumEstimateLineDescriptionLength);

        var result = Parse(AudatexEstimateFixture.Build(labourIncludes: includes));

        Assert.Equal(6, result.Lines.Count);
        var cut = result.Lines[1];
        Assert.Equal(whole[..AssessmentPolicy.MaximumEstimateLineDescriptionLength], cut.Description);
        Assert.Equal("repair", cut.Type);
        Assert.Equal(1.2m, cut.WorkUnits);
        Assert.Equal(2.1m, result.SourceTotals!.PanelWorkUnits);
        Assert.Equal("R + R FRONT BUMPER", result.Lines[0].Description);

        var normalized = AssessmentPolicy.NormalizeRepairSpecificationLines(result.Lines);
        Assert.Equal(cut.Description, normalized[1].Description);
    }

    [Fact]
    public void TheDocumentNamesItsProviderItsPrintedTotalsAndEachRowsIdentity()
    {
        var result = Parse(AudatexEstimateFixture.Build());

        Assert.Equal(AudatexEstimatePdfParser.ProviderName, result.ProviderName);

        // The document's own printed section totals are carried as evidence:
        // Pegasus still costs the estimate from the rows at its own rate,
        // discounts and VAT categories, and a figure that disagrees with that
        // calculation is retained beside it rather than adopted.
        var totals = Assert.IsType<EstimateSourceTotals>(result.SourceTotals);
        Assert.Equal(2.1m, totals.PanelWorkUnits);
        Assert.Equal(1.62m, totals.PaintWorkUnits);
        Assert.Equal(620.20m, totals.Parts);
        Assert.Equal(110.00m, totals.Specialist);
        Assert.Null(totals.Net);

        // The LABOUR heading's "Price = £80.00/HR" picks the new spec's card.
        Assert.Equal(80.00m, result.LabourRate);

        // A row's identity is its section and its ordinal within that section,
        // so it survives the four sections being concatenated into one set.
        Assert.Equal(
            ["labour:1", "labour:2", "paint:1", "parts:1", "parts:2", "extras:1"],
            result.Lines.Select(line => line.SourceRowIdentity));
    }

    [Fact]
    public void EachSectionsOwnTimeBasisConvertsItsWorkUnitsToHours()
    {
        // A BMW report prints 12 WU to the hour for labour and 10 for paint.
        var result = Parse(AudatexEstimateFixture.Build(labourUnitsPerHour: 12));

        Assert.Equal<decimal?>([0.75m, 1m], result.Lines.Take(2).Select(line => line.WorkUnits));
        Assert.Equal(1.62m, result.Lines[2].PaintWorkUnits);
        Assert.Equal(1.75m, result.SourceTotals!.PanelWorkUnits);
        Assert.Equal(1.62m, result.SourceTotals.PaintWorkUnits);
    }

    /// <summary>
    /// The LABOUR heading's price per hour is the labour rate; PAINT WORK's
    /// stands in only when LABOUR prints none, and a report that prints
    /// neither still imports, with no rate.
    /// </summary>
    [Fact]
    public void TheLabourHeadingsPricePerHourIsTheLabourRate()
    {
        Assert.Equal(1103.06m, Parse(AudatexEstimateFixture.Build(labourPrice: "£1,103.06", paintPrice: "£90.00")).LabourRate);
        Assert.Equal(90.00m, Parse(AudatexEstimateFixture.Build(labourPrice: null, paintPrice: "£90.00")).LabourRate);

        var neither = Parse(AudatexEstimateFixture.Build(labourPrice: null, paintPrice: null));
        Assert.Null(neither.LabourRate);
        Assert.Equal(6, neither.Lines.Count);
    }

    [Theory]
    [InlineData("labour", null, 10)]
    [InlineData("paint", 10, null)]
    public void RejectsASectionWithoutItsTimeBasis(string section, int? labourUnitsPerHour, int? paintUnitsPerHour)
    {
        var bytes = AudatexEstimateFixture.Build(
            labourUnitsPerHour: labourUnitsPerHour, paintUnitsPerHour: paintUnitsPerHour);

        var rejection = Assert.Throws<EstimateParseRejectedException>(() => Parse(bytes));
        Assert.Equal(
            $"The estimate's {section} time basis could not be read, so nothing was imported.",
            rejection.Message);
    }

    [Fact]
    public void RejectsAPaintSectionWithAPrintedTotalAndNoLines()
    {
        // With no column heading no paint row can be placed, so the section's
        // Total Work Units of 16.2 has no lines; losing them all is refused,
        // never imported as a report without paint.
        var bytes = AudatexEstimateFixture.Build(paintColumnHeading: false);

        var rejection = Assert.Throws<EstimateParseRejectedException>(() => Parse(bytes));
        Assert.Equal(
            "The paint lines do not add up to the document's own printed total, so nothing was imported.",
            rejection.Message);
    }

    [Fact]
    public void ThePaintAndMaterialTotalSitsOnTheFirstPaintLine()
    {
        var result = Parse(AudatexEstimateFixture.Build(paintMaterials: "£240.55"));

        Assert.Equal(6, result.Lines.Count);
        Assert.Equal(240.55m, result.Lines[2].Materials);
        Assert.Single(result.Lines, line => line.Materials is not null);
        Assert.Equal(240.55m, result.SourceTotals!.Materials);
    }

    [Fact]
    public void CalculationBlockPaintMaterialCostsLandAsMaterialsWhenNoMaterialCostSection()
    {
        // A full report whose assessor set a fixed paint/material cost prints
        // no MATERIAL COST section: the Calculation block's "Paint Material
        // Costs" row carries the total, followed by a "Fixed" row.
        var result = Parse(AudatexEstimateFixture.Build(
            calculationPaintMaterials: ("Paint Material Costs", "£499.22", FixedRow: true)));

        Assert.Equal(6, result.Lines.Count);
        Assert.Equal(499.22m, result.Lines[2].Materials);
        Assert.Single(result.Lines, line => line.Materials is not null);
        Assert.Equal(499.22m, result.SourceTotals!.Materials);
    }

    [Fact]
    public void StandardCalculationBlockDoesNotChangeMaterials()
    {
        // Standard full reports print a MATERIAL COST section and label their
        // Calculation row "Total Paint/Material"; materials still come from
        // the MATERIAL COST row alone.
        var result = Parse(AudatexEstimateFixture.Build(
            paintMaterials: "£240.55",
            calculationPaintMaterials: ("Total Paint/Material", "£240.55", FixedRow: false)));

        Assert.Equal(6, result.Lines.Count);
        Assert.Equal(240.55m, result.Lines[2].Materials);
        Assert.Single(result.Lines, line => line.Materials is not null);
        Assert.Equal(240.55m, result.SourceTotals!.Materials);
    }

    [Fact]
    public void RejectsWhenBothMaterialCostSectionAndCalculationPaintMaterialCostsPrint()
    {
        var bytes = AudatexEstimateFixture.Build(
            paintMaterials: "£240.55",
            calculationPaintMaterials: ("Paint Material Costs", "£499.22", FixedRow: true));

        var rejection = Assert.Throws<EstimateParseRejectedException>(() => Parse(bytes));
        Assert.Equal(
            "The estimate prints more than one paint and material total, so nothing was imported.",
            rejection.Message);
    }

    [Fact]
    public void RejectsWhenPartsDoNotAddUpToTheDocumentsOwnSubTotal()
    {
        var bytes = AudatexEstimateFixture.Build(partsSubTotal: "£999.99");

        var rejection = Assert.Throws<EstimateParseRejectedException>(() => Parse(bytes));
        Assert.Contains("parts", rejection.Message, StringComparison.Ordinal);
        Assert.Contains("nothing was imported", rejection.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ASundryAmountLandsAsOneNewPartAndTotalPartsIsTheSourceTotal()
    {
        // The Sub Total less a nil deduction, plus the sundry amount,
        // is the printed Total Parts; the sundry amount is one more parts line.
        var result = Parse(AudatexEstimateFixture.Build(
            partsDeduction: ("0.0", "£0.00"), partsSundry: "£21.71", partsTotal: "£641.91"));

        Assert.Equal(7, result.Lines.Count);
        var sundry = result.Lines[5];
        Assert.Equal("new_part", sundry.Type);
        Assert.Null(sundry.GuideCode);
        Assert.Equal("Sundry Parts", sundry.Description);
        Assert.Equal(21.71m, sundry.Price);
        Assert.False(sundry.Unpriced);
        Assert.Equal("case", sundry.EvidenceLabel);
        Assert.Equal(
            ["labour:1", "labour:2", "paint:1", "parts:1", "parts:2", "parts:3", "extras:1"],
            result.Lines.Select(line => line.SourceRowIdentity));
        Assert.Equal(641.91m, result.SourceTotals!.Parts);
        Assert.Null(result.Discounts);
    }

    [Fact]
    public void ADeductionFromRrpBecomesThePartsDiscount()
    {
        // Sub Total £442.03 less 5 % is £419.93, and the sundry £6.30
        // makes the printed Total Parts £426.23. The 5 % lands as the
        // estimate's parts discount, a fraction of one.
        var result = Parse(AudatexEstimateFixture.Build(
            pricedPart: "£442.03", partsSubTotal: "£442.03",
            partsDeduction: ("5", "-£22.10"), partsSundry: "£6.30", partsTotal: "£426.23"));

        Assert.Equal(
            new EstimateDiscounts(Parts: 0.05m, Materials: 0m, Specialist: 0m, Overall: 0m),
            result.Discounts);
        Assert.Equal(442.03m, result.Lines[3].Price);
        var sundry = Assert.Single(result.Lines, line => line.Description == "Sundry Parts");
        Assert.Equal(6.30m, sundry.Price);
        Assert.Equal(426.23m, result.SourceTotals!.Parts);
    }

    [Fact]
    public void RejectsWhenSubTotalLessDeductionPlusSundryIsNotTotalParts()
    {
        var bytes = AudatexEstimateFixture.Build(
            partsDeduction: ("5", "-£31.01"), partsSundry: "£6.30", partsTotal: "£620.20");

        var rejection = Assert.Throws<EstimateParseRejectedException>(() => Parse(bytes));
        Assert.Equal(
            "The parts lines do not add up to the document's own printed total, so nothing was imported.",
            rejection.Message);
    }

    [Fact]
    public void AnEstimateWithoutAPartsFooterStillImports()
    {
        // An older report prints nothing under the parts Sub Total: the Sub
        // Total stays the parts source total, with no sundry line or discount.
        var result = Parse(AudatexEstimateFixture.Build());

        Assert.Equal(620.20m, result.SourceTotals!.Parts);
        Assert.DoesNotContain(result.Lines, line => line.Description == "Sundry Parts");
        Assert.Null(result.Discounts);
    }

    [Fact]
    public void ASpecialistLabourLineIsSpecialistByHours()
    {
        // "1000 Specialist QC AND ROAD TEST 12.0*" at 12 WU to the hour
        // is one hour of Specialist by hours, never a remove and refit.
        var result = Parse(AudatexEstimateFixture.Build(
            specialistLabour: true, labourUnitsPerHour: 12, labourTotalWorkUnits: "33.0"));

        Assert.Equal(7, result.Lines.Count);
        var specialist = result.Lines[2];
        Assert.Equal("specialist_wu", specialist.Type);
        Assert.Equal("1000", specialist.GuideCode);
        Assert.Equal("Specialist QC AND ROAD TEST", specialist.Description);
        Assert.Equal(1m, specialist.WorkUnits);
        Assert.Null(specialist.Price);
        Assert.Equal("labour:3", specialist.SourceRowIdentity);
        Assert.Equal("REPAIR WING (TRIM REMOVED)", result.Lines[1].Description);
        Assert.Equal(2.75m, result.SourceTotals!.PanelWorkUnits);
    }

    [Fact]
    public void RejectsWhenWorkUnitsDoNotAddUpToTheDocumentsOwnTotal()
    {
        var bytes = AudatexEstimateFixture.Build(labourTotalWorkUnits: "20.0");

        var rejection = Assert.Throws<EstimateParseRejectedException>(() => Parse(bytes));
        Assert.Contains("labour", rejection.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AValuesAsteriskJoinedToItReadsAsTheSameValue()
    {
        // "12.0*" printed as one word imports as "12.0" with a separate "*".
        // The fixture joins the mark on both paths a value takes to
        // ParseLineValue: the labour value on its own baseline one point below
        // its description (TryAttachValueRow) and the Extras price on its
        // description's baseline (ReadLineRow) (#1921).
        var joined = Parse(AudatexEstimateFixture.Build(joinedAsterisk: true));
        var apart = Parse(AudatexEstimateFixture.Build());

        Assert.Equal(1.2m, joined.Lines[1].WorkUnits);
        Assert.Equal(110.00m, joined.Lines[5].Price);
        Assert.Equal(apart.Lines.Select(line => line.WorkUnits), joined.Lines.Select(line => line.WorkUnits));
        Assert.Equal(apart.Lines.Select(line => line.Price), joined.Lines.Select(line => line.Price));
        Assert.Equal(apart.SourceTotals, joined.SourceTotals);
    }

    [Fact]
    public void RejectsAValueThatCannotBeMatchedToItsLine()
    {
        // A second amount for the same line has no valueless line to pair with.
        var bytes = AudatexEstimateFixture.Build(extraOrphanAmount: true);

        var rejection = Assert.Throws<EstimateParseRejectedException>(() => Parse(bytes));
        Assert.Contains("could not be matched", rejection.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsWhenTheDocumentIdentityIsMissing()
    {
        var bytes = AudatexEstimateFixture.Build(includeIdentity: false);

        var rejection = Assert.Throws<EstimateParseRejectedException>(() => Parse(bytes));
        Assert.Contains("assessment number and version", rejection.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ALongAddressHeaderOnALaterPageIsNotReadAsALabourRow()
    {
        // A trader with a long address pushes the repeating header's
        // "Version: ... Printed: <date>" row below the old fixed header line.
        // With a section open across the page break that row must still be
        // header, never a body row whose date is read as an amount.
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var first = builder.AddPage(PageSize.A4);
        var second = builder.AddPage(PageSize.A4);
        void Text(PdfPageBuilder page, double x, double y, string text) =>
            page.AddText(text, 9, new PdfPoint(x, y), font);

        void Header(PdfPageBuilder page)
        {
            Text(page, 20, 724, "Assessment Number:");
            Text(page, 167, 724, "TEST02");
            Text(page, 20, 708, "Version:");
            Text(page, 80, 708, "V1/1");
            Text(page, 432, 708, "Printed:");
            Text(page, 490, 708, "19/05/2026");
        }

        Header(first);
        Text(first, 20, 660, "LABOUR");
        Text(first, 291, 660, "Time Basis 10 WU = 1 HR.");
        Text(first, 20, 648, "Number");
        Text(first, 159, 648, "Description");
        Text(first, 485, 648, "Work");
        Text(first, 518, 648, "Units");
        Text(first, 20, 636, "12 34 567");
        Text(first, 159, 636, "R + R FRONT BUMPER");
        Text(first, 522, 635, "9.0");
        Text(first, 20, 22, "Audatex System Using Manufacturer Times");

        Header(second);
        Text(second, 20, 660, "0742");
        Text(second, 159, 660, "REPAIR WING");
        Text(second, 522, 659, "12.0");
        Text(second, 259, 640, "Total");
        Text(second, 291, 640, "Work");
        Text(second, 324, 640, "Units");
        Text(second, 515, 640, "21.0");
        Text(second, 20, 22, "Audatex System Using Manufacturer Times");

        var result = Parse(builder.Build());

        Assert.Equal("TEST02 V1/1", result.SourceVersion);
        Assert.Equal<decimal?>([0.9m, 1.2m], result.Lines.Select(line => line.WorkUnits));
        Assert.Equal(2.1m, result.SourceTotals!.PanelWorkUnits);
    }

    /// <summary>
    /// The invoice form, the Audatex print with a claim reference and no
    /// assessment number, reads as a full report does: every line with its
    /// own units or money across the page breaks, the parts footer, and the
    /// claim reference and created date as the document's identity.
    /// </summary>
    [Fact]
    public void TheInvoiceFormParsesEveryLineWithItsOwnMoney()
    {
        var result = Parse(AudatexEstimateFixture.BuildInvoiceForm());

        Assert.Equal("QX000123 01/12/2026", result.SourceVersion);
        Assert.Equal(AudatexEstimatePdfParser.ProviderName, result.ProviderName);
        Assert.Equal(31, result.Lines.Count);

        // "WU=1" printed as one word is the time basis: 10 work units to the hour.
        var labour = LinesOf(result, "labour");
        Assert.Equal<decimal?>(
            [0.3m, 0.8m, 0.2m, 0.4m, 0.1m, 1.2m, 0.5m, 0.8m, 1m, 0.8m, 0.8m, 0.3m],
            labour.Select(line => line.WorkUnits));
        Assert.Equal("rnr", labour[0].Type);
        Assert.Equal("11 22 33 AAA", labour[0].GuideCode);
        Assert.Equal("DIAGNOSTIC SCAN (BEFORE AND AFTER REPAIR)", labour[0].Description);
        Assert.Equal("R + R FRONT BUMPER COVER INCLUDES: R + R FOG LAMPS", labour[1].Description);
        Assert.Equal("NO NUMBER", labour[4].GuideCode);
        Assert.Equal("repair", labour[5].Type);
        Assert.Equal("check_labour", labour[11].Type);
        Assert.All(labour, line => Assert.Null(line.Price));

        // The paint column heading prints the paint type, not "Description".
        var paint = LinesOf(result, "paint");
        Assert.Equal<decimal?>([0.8m, 0.3m, 1.4m, 0.2m, 0.4m, 2m], paint.Select(line => line.PaintWorkUnits));
        Assert.Equal(
            ["paint_new", "paint_new", "paint_repair", "paint_repair", "paint_repair", "paint_prep"],
            paint.Select(line => line.Type));
        Assert.Equal("FRONT LOWER SPOILER NEW PART PAINT", paint[0].Description);
        Assert.Null(paint[5].GuideCode);
        Assert.Equal("PREPARATION FOR PRE-PAINTING", paint[5].Description);
        Assert.All(paint, line => Assert.Null(line.WorkUnits));

        // Sub Total £337.00 less a nil deduction, plus Sundry Parts £11.80,
        // is the printed Total Parts £348.80.
        var parts = LinesOf(result, "parts");
        Assert.Equal<decimal?>(
            [188.40m, 96.25m, 24.80m, 7.15m, 2.40m, 18.00m, 11.80m],
            parts.Select(line => line.Price));
        Assert.Equal("3100", parts[0].GuideCode);
        Assert.Equal("FRONT LOWER SPOILER", parts[0].Description);
        Assert.Equal("1AB 807 061 A GRU", parts[0].PartNumber);
        Assert.Equal("0%", parts[0].Betterment);
        Assert.Equal("Sundry Parts", parts[6].Description);
        Assert.Null(result.Discounts);

        var extras = LinesOf(result, "extras");
        Assert.Equal<decimal?>(
            [30.00m, 18.50m, 40.00m, 12.25m, 22.00m, 9.75m],
            extras.Select(line => line.Price));
        Assert.All(extras, line => Assert.Equal("specialist_fixed", line.Type));
        Assert.Equal("Compliance Check", extras[0].Description);

        var totals = Assert.IsType<EstimateSourceTotals>(result.SourceTotals);
        Assert.Equal(7.2m, totals.PanelWorkUnits);
        Assert.Equal(5.1m, totals.PaintWorkUnits);
        Assert.Equal(348.80m, totals.Parts);
        Assert.Equal(132.50m, totals.Specialist);
        Assert.All(result.Lines, line => Assert.Equal("case", line.EvidenceLabel));
    }

    /// <summary>
    /// The invoice form's "Total Paint/Materials Costs", in its Calculation
    /// block, is the paint and material total, and lands where a full
    /// report's "Total Paint And Material Cost" does: on the first paint line.
    /// </summary>
    [Fact]
    public void TheInvoiceFormsPaintAndMaterialTotalComesFromItsCalculationBlock()
    {
        var result = Parse(AudatexEstimateFixture.BuildInvoiceForm());

        var materials = Assert.Single(result.Lines, line => line.Materials is not null);
        Assert.Equal("paint:1", materials.SourceRowIdentity);
        Assert.Equal(412.36m, materials.Materials);
        Assert.Equal(412.36m, result.SourceTotals!.Materials);
    }

    /// <summary>
    /// The invoice form prints no rate. Total Panel/Mechanical £708.84 over
    /// the labour's 7.2 hours (72.0 WU at 10 to the hour) is £98.45, which
    /// gives £708.84 back, so it is the labour rate. Total Paintwork £502.10
    /// over 5.1 hours is £98.45 to the penny, which gives £502.095, £502.10
    /// to the penny, so it stands in when labour has no rate. £708.85 is a
    /// penny that no rate to the penny reproduces over 7.2 hours, so labour
    /// has none; with paint the same, the estimate has none.
    /// </summary>
    [Fact]
    public void TheInvoiceFormsRateIsKeptOnlyWhenItGivesThePrintedMoneyBack()
    {
        Assert.Equal(98.45m, Parse(AudatexEstimateFixture.BuildInvoiceForm()).LabourRate);
        Assert.Equal(
            100.00m,
            Parse(AudatexEstimateFixture.BuildInvoiceForm(panelMechanical: "£708.85", paintwork: "£510.00")).LabourRate);
        Assert.Equal(98.45m, Parse(AudatexEstimateFixture.BuildInvoiceForm(panelMechanical: "£708.85")).LabourRate);

        var neither = Parse(AudatexEstimateFixture.BuildInvoiceForm(panelMechanical: "£708.85", paintwork: "£502.11"));
        Assert.Null(neither.LabourRate);
        Assert.Equal(31, neither.Lines.Count);
    }

    /// <summary>
    /// Every page of the invoice form repeats its header block down to the
    /// "Claim Reference: ... Created: ..." row, under the body's top line.
    /// LABOUR runs across the break from page one to two and Extras from page
    /// two to three, and that row's date never reads as an amount in them.
    /// </summary>
    [Fact]
    public void TheInvoiceFormsPageFurnitureIsNotReadAsALine()
    {
        var result = Parse(AudatexEstimateFixture.BuildInvoiceForm());

        var labour = LinesOf(result, "labour");
        Assert.Equal(12, labour.Length);
        Assert.Equal(["CHECK AND ROAD TEST", "CHECK SENSORS PRE REPAIR"], labour[8..10].Select(line => line.Description));
        Assert.Equal(1m, labour[8].WorkUnits);
        Assert.Equal(0.8m, labour[9].WorkUnits);
        Assert.Equal("Compliance Check", LinesOf(result, "extras")[0].Description);
        Assert.All(result.Lines, line =>
        {
            Assert.DoesNotContain("Claim", line.Description, StringComparison.Ordinal);
            Assert.DoesNotContain("Invoice", line.Description, StringComparison.Ordinal);
            Assert.DoesNotContain("Repair Centre", line.Description, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void RejectsAnInvoiceFormWithoutItsClaimReference()
    {
        var bytes = AudatexEstimateFixture.BuildInvoiceForm(claimReference: null);

        var rejection = Assert.Throws<EstimateParseRejectedException>(() => Parse(bytes));
        Assert.Equal(
            "The estimate's assessment number and version could not be read, so nothing was imported.",
            rejection.Message);
    }

    [Fact]
    public void RejectsAnInvoiceFormPaintSectionWithAPrintedTotalAndNoLines()
    {
        var bytes = AudatexEstimateFixture.BuildInvoiceForm(paintColumnHeading: false);

        var rejection = Assert.Throws<EstimateParseRejectedException>(() => Parse(bytes));
        Assert.Equal(
            "The paint lines do not add up to the document's own printed total, so nothing was imported.",
            rejection.Message);
    }

    /// <summary>
    /// The invoice form prints Total Extras' amount alone a point above the
    /// label, where a full report prints a line's value just below its line:
    /// it is the section's total, never a line's value.
    /// </summary>
    [Fact]
    public void TheInvoiceFormsTotalExtrasPrintedAboveItsLabelClosesExtras()
    {
        var result = Parse(AudatexEstimateFixture.BuildInvoiceForm());

        Assert.Equal(132.50m, result.SourceTotals!.Specialist);
        Assert.Equal(132.50m, LinesOf(result, "extras").Sum(line => line.Price));
    }

    [Fact]
    public void RejectsAnInvoiceFormWhoseExtrasDoNotAddUpToTotalExtras()
    {
        var bytes = AudatexEstimateFixture.BuildInvoiceForm(extrasTotal: "£132.51");

        var rejection = Assert.Throws<EstimateParseRejectedException>(() => Parse(bytes));
        Assert.Equal(
            "The specialist charges lines do not add up to the document's own printed total, so nothing was imported.",
            rejection.Message);
    }

    private const string PrintedTotalsDoNotReconcile =
        "The document's printed totals do not reconcile; nothing was imported.";

    /// <summary>
    /// The default report's Calculation block with an Additional Costs list of
    /// an invented £18.40 row beside Cost of Specialist (the £110.00 Extras),
    /// a fixed paint and material cost of £50.00, and totals that add up.
    /// </summary>
    private static AudatexCalculationRows CalculationWithAdditionalCost(string specialist = "£110.00") =>
        AudatexCalculationRows.For(50.00m, [("Underbody Wax External", "£18.40"), ("Cost of Specialist", specialist)]);

    private static byte[] ReportWithCalculation(AudatexCalculationRows calculation, string? paintMaterials = null) =>
        AudatexEstimateFixture.Build(
            paintMaterials: paintMaterials,
            calculationPaintMaterials: paintMaterials is null
                ? ("Paint Material Costs", "£50.00", FixedRow: true)
                : ("Total Paint/Material", paintMaterials, FixedRow: false),
            calculation: calculation);

    [Fact]
    public void AnAdditionalCostWithItsLastPenceDigitWrappedInTheMoneyColumnImports()
    {
        var result = Parse(AudatexEstimateFixture.Build(
            calculationPaintMaterials: ("Paint Material Costs", "£50.00", FixedRow: true),
            calculation: CalculationWithAdditionalCost(), splitSpecialistDigitOffset: 0));

        Assert.Equal(110.00m, LinesOf(result, "extras").Sum(line => line.Price));
        Assert.Equal(18.40m, Assert.Single(LinesOf(result, "additional")).Price);
        Assert.Equal(128.40m, result.SourceTotals!.Specialist);
        Assert.Equal(1096.20m, result.SourceTotals.Net);
        Assert.Equal(219.24m, result.SourceTotals.Vat);
        Assert.Equal(1315.44m, result.SourceTotals.Gross);
    }

    [Fact]
    public void ASeparatedDigitOutsideTheMoneyColumnDoesNotCompleteAnAmount()
    {
        var pdf = AudatexEstimateFixture.Build(
            calculationPaintMaterials: ("Paint Material Costs", "£50.00", FixedRow: true),
            calculation: CalculationWithAdditionalCost(), splitSpecialistDigitOffset: 15);

        var refusal = Assert.Throws<EstimateParseRejectedException>(() => Parse(pdf));
        Assert.Equal("The estimate's Additional Costs row could not be read as an amount, so nothing was imported.", refusal.Message);
    }

    [Fact]
    public void AWrappedDigitThatDoesNotReconcileRefusesTheImport()
    {
        var calculation = CalculationWithAdditionalCost() with { TotalAdditionalCosts = "£128.41" };
        var pdf = AudatexEstimateFixture.Build(
            calculationPaintMaterials: ("Paint Material Costs", "£50.00", FixedRow: true),
            calculation: calculation, splitSpecialistDigitOffset: 0);

        var refusal = Assert.Throws<EstimateParseRejectedException>(() => Parse(pdf));
        Assert.Equal(PrintedTotalsDoNotReconcile, refusal.Message);
    }

    /// <summary>
    /// #2772: a row of the Calculation block's Additional Costs list other
    /// than Cost of Specialist is one fixed Specialist line named as printed
    /// (operator, 15 December 2026), and the lines then add up to the printed
    /// Grand Total: £297.60 labour + £50.00 materials + £620.20 parts +
    /// £110.00 Extras + £18.40 = £1,096.20, VAT £219.24.
    /// </summary>
    [Fact]
    public void CalculationAdditionalCostBecomesOneSpecialistLineAtItsPrintedAmount()
    {
        var result = Parse(ReportWithCalculation(CalculationWithAdditionalCost()));

        var additional = Assert.Single(LinesOf(result, "additional"));
        Assert.Equal("specialist_fixed", additional.Type);
        Assert.Equal("Underbody Wax External", additional.Description);
        Assert.Equal(18.40m, additional.Price);
        Assert.Equal(7, result.Lines.Count);
        Assert.Equal(110.00m, LinesOf(result, "extras").Sum(line => line.Price));

        var totals = result.SourceTotals!;
        Assert.Equal(128.40m, totals.Specialist);
        Assert.Equal(1096.20m, totals.Net);
        Assert.Equal(219.24m, totals.Vat);
        Assert.Equal(1315.44m, totals.Gross);
        Assert.Equal(
            totals.Net,
            result.Lines.Sum(line => (line.Price ?? 0m) + (line.Materials ?? 0m))
                + ((totals.PanelWorkUnits + totals.PaintWorkUnits) * result.LabourRate));
    }

    [Fact]
    public void ZeroAdditionalCostAddsNoLine()
    {
        var result = Parse(ReportWithCalculation(AudatexCalculationRows.For(
            50.00m, [("Underbody Wax External", "£0.00"), ("Cost of Specialist", "£110.00")])));

        Assert.Empty(LinesOf(result, "additional"));
        Assert.Equal(6, result.Lines.Count);
        Assert.Equal(1077.80m, result.SourceTotals!.Net);
    }

    [Fact]
    public void AStandardReportsTotalPaintMaterialRowJoinsTheGrandTotal()
    {
        var result = Parse(ReportWithCalculation(
            AudatexCalculationRows.For(240.55m, [("Cost of Specialist", "£110.00")]), paintMaterials: "£240.55"));

        Assert.Empty(LinesOf(result, "additional"));
        Assert.Equal(240.55m, result.SourceTotals!.Materials);
        Assert.Equal(1268.35m, result.SourceTotals.Net);
    }

    [Theory]
    [InlineData("cost-of-specialist-is-not-total-extras")]
    [InlineData("rows-miss-their-total")]
    [InlineData("list-without-its-total")]
    [InlineData("total-labour-two-pence-low")]
    [InlineData("grand-total-two-pence-out")]
    [InlineData("vat-two-pence-out")]
    [InlineData("gross-two-pence-low")]
    [InlineData("total-paint-material-is-not-the-material-cost")]
    [InlineData("gross-without-its-vat")]
    public void ACalculationBlockThatDoesNotAddUpRefusesTheImport(string scenario)
    {
        var calculation = CalculationWithAdditionalCost();
        var bytes = scenario switch
        {
            "cost-of-specialist-is-not-total-extras" => ReportWithCalculation(CalculationWithAdditionalCost("£110.01")),
            "rows-miss-their-total" => ReportWithCalculation(calculation with { TotalAdditionalCosts = "£128.41" }),
            "list-without-its-total" => ReportWithCalculation(calculation with { TotalAdditionalCosts = null }),
            "total-labour-two-pence-low" => ReportWithCalculation(calculation with { TotalLabour = "£297.58" }),
            "grand-total-two-pence-out" => ReportWithCalculation(calculation with { GrandTotalExclVat = "£1,096.22" }),
            "vat-two-pence-out" => ReportWithCalculation(calculation with { Vat = "£219.26" }),
            "gross-two-pence-low" => ReportWithCalculation(calculation with { GrandTotalInclVat = "£1,315.42" }),
            "gross-without-its-vat" => ReportWithCalculation(calculation with { Vat = null, GrandTotalInclVat = "£1,000.00" }),
            _ => AudatexEstimateFixture.Build(
                paintMaterials: "£240.55",
                calculationPaintMaterials: ("Total Paint/Material", "£240.56", FixedRow: false),
                calculation: AudatexCalculationRows.For(240.55m, [("Cost of Specialist", "£110.00")])),
        };

        var rejection = Assert.Throws<EstimateParseRejectedException>(() => Parse(bytes));
        Assert.Equal(PrintedTotalsDoNotReconcile, rejection.Message);
    }

    /// <summary>
    /// Total Labour, Grand Total Excl VAT, VAT and Grand Total Incl VAT pass
    /// when they are within 1p (operator, 16 December 2026): a print that
    /// works a total from unrounded figures sits a penny off the rounded rows
    /// above it. The block adds up as £168.00 + £129.60 = £297.60 labour,
    /// £1,096.20 net, £219.24 VAT, £1,315.44 gross; each scenario prints one
    /// of those a penny out, and every line still imports.
    /// </summary>
    [Theory]
    [InlineData("total-labour-a-penny-low")]
    [InlineData("grand-total-a-penny-out")]
    [InlineData("vat-a-penny-out")]
    [InlineData("gross-a-penny-low")]
    public void ACalculationTotalAPennyOutStillImports(string scenario)
    {
        var calculation = CalculationWithAdditionalCost();
        var result = Parse(ReportWithCalculation(scenario switch
        {
            "total-labour-a-penny-low" => calculation with { TotalLabour = "£297.59" },
            "grand-total-a-penny-out" => calculation with { GrandTotalExclVat = "£1,096.21" },
            "vat-a-penny-out" => calculation with { Vat = "£219.25" },
            _ => calculation with { GrandTotalInclVat = "£1,315.43" },
        }));

        Assert.Equal(7, result.Lines.Count);
        Assert.Equal(128.40m, result.SourceTotals!.Specialist);
    }

    [Fact]
    public void AnAdditionalCostRowWithoutAReadableAmountRefusesTheImport()
    {
        var bytes = ReportWithCalculation(CalculationWithAdditionalCost() with
        {
            AdditionalCosts = [("Underbody Wax External", "TBA"), ("Cost of Specialist", "£110.00")],
        });

        var rejection = Assert.Throws<EstimateParseRejectedException>(() => Parse(bytes));
        Assert.Equal(
            "The estimate's Additional Costs row could not be read as an amount, so nothing was imported.",
            rejection.Message);
    }

    /// <summary>
    /// A repeated row refuses even when the totals balance with it: two
    /// £18.40 rows of one label beside Cost of Specialist, totalled £146.80.
    /// </summary>
    [Fact]
    public void ARepeatedAdditionalCostRowRefusesTheImportEvenWhenTheTotalsBalance()
    {
        var bytes = ReportWithCalculation(AudatexCalculationRows.For(50.00m,
        [
            ("Underbody Wax External", "£18.40"),
            ("Underbody Wax External", "£18.40"),
            ("Cost of Specialist", "£110.00"),
        ]));

        var rejection = Assert.Throws<EstimateParseRejectedException>(() => Parse(bytes));
        Assert.Equal(
            "The estimate prints more than one Underbody Wax External row, so nothing was imported.",
            rejection.Message);
    }

    [Fact]
    public void DistinctAdditionalCostRowsAtOneAmountEachBecomeALine()
    {
        var result = Parse(ReportWithCalculation(AudatexCalculationRows.For(50.00m,
        [
            ("Underbody Wax External", "£18.40"),
            ("Cavity Wax Internal", "£18.40"),
            ("Cost of Specialist", "£110.00"),
        ])));

        Assert.Equal(
            ["Underbody Wax External", "Cavity Wax Internal"],
            LinesOf(result, "additional").Select(line => line.Description ?? string.Empty));
        Assert.Equal(146.80m, result.SourceTotals!.Specialist);
    }

    [Fact]
    public void AVatRowWhosePercentCannotBeReadRefusesTheImport()
    {
        var bytes = ReportWithCalculation(CalculationWithAdditionalCost() with { VatLabel = "VAT @ TBA %" });

        var rejection = Assert.Throws<EstimateParseRejectedException>(() => Parse(bytes));
        Assert.Equal(
            "The estimate's VAT row could not be read as an amount, so nothing was imported.",
            rejection.Message);
    }

    /// <summary>
    /// A report that prints no Grand Total imports exactly as before
    /// (operator, 15 December 2026), however its Additional Costs list reads:
    /// here an unreadable row and a total that matches nothing.
    /// </summary>
    [Fact]
    public void AReportWithoutAGrandTotalImportsAsBefore()
    {
        var before = Parse(AudatexEstimateFixture.Build(
            calculationPaintMaterials: ("Paint Material Costs", "£50.00", FixedRow: true)));
        var result = Parse(ReportWithCalculation(CalculationWithAdditionalCost() with
        {
            AdditionalCosts = [("Underbody Wax External", "£18.40"), ("Cavity Wax Internal", "TBA")],
            TotalAdditionalCosts = "£999.00",
            GrandTotalExclVat = null,
            Vat = null,
            GrandTotalInclVat = null,
        }));

        Assert.Equal(before.Lines, result.Lines);
        Assert.Equal(before.SourceTotals, result.SourceTotals);
        Assert.Equal(before.LabourRate, result.LabourRate);
        Assert.Null(result.SourceTotals!.Net);
    }

    /// <summary>
    /// The invoice form prints its Calculation totals' amounts alone just
    /// above their labels; Overall Discount, the Grand Total rows and VAT are
    /// joined to their labels as the "Total" rows are, and the block adds up:
    /// £1,210.94 + £412.36 + £348.80 + £132.50 = £2,104.60.
    /// </summary>
    [Fact]
    public void TheInvoiceFormsGrandTotalRowsAreReadAndReconciled()
    {
        var totals = Parse(AudatexEstimateFixture.BuildInvoiceForm()).SourceTotals!;
        Assert.Equal(2104.60m, totals.Net);
        Assert.Equal(420.92m, totals.Vat);
        Assert.Equal(2525.52m, totals.Gross);

        // A discount printed signed and zero is no discount.
        Assert.Equal(2104.60m, Parse(AudatexEstimateFixture.BuildInvoiceForm(overallDiscount: "-£0.00")).SourceTotals!.Net);

        // A Grand Total a penny out still imports, as on a full report.
        Assert.Equal(2104.61m, Parse(AudatexEstimateFixture.BuildInvoiceForm(grandTotalExclVat: "£2,104.61")).SourceTotals!.Net);
    }

    [Theory]
    [InlineData("overall-discount")]
    [InlineData("additional-costs-above-total-extras")]
    [InlineData("grand-total-two-pence-out")]
    public void AnInvoiceFormThatDoesNotAddUpRefusesTheImport(string scenario)
    {
        var bytes = scenario switch
        {
            "overall-discount" => AudatexEstimateFixture.BuildInvoiceForm(overallDiscount: "-£5.00"),
            "additional-costs-above-total-extras" => AudatexEstimateFixture.BuildInvoiceForm(additionalCostsTotal: "£150.00"),
            _ => AudatexEstimateFixture.BuildInvoiceForm(grandTotalExclVat: "£2,104.62"),
        };

        var rejection = Assert.Throws<EstimateParseRejectedException>(() => Parse(bytes));
        Assert.Equal(PrintedTotalsDoNotReconcile, rejection.Message);
    }

    /// <summary>A section's lines, by the section their row identity names.</summary>
    private static EstimateLineInput[] LinesOf(ParsedEstimate result, string section) =>
        result.Lines
            .Where(line => line.SourceRowIdentity!.StartsWith(section + ":", StringComparison.Ordinal))
            .ToArray();

    /// <summary>
    /// Page one's header, above the assessment number, names the company that
    /// produced the report; the vehicle details give its VIN and odometer.
    /// The layout is the real reports'.
    /// </summary>
    [Fact]
    public void ReadsTheHeaderVinAndOdometerTheReportPrints()
    {
        var result = Parse(AudatexEstimateFixture.Build(
            header: "TEL: COLLISION ENGINEERS", vin: "WVWZZZ1KZAW000001", odometer: "24,534 miles"));

        Assert.Equal("TEL: COLLISION ENGINEERS 1 TEST ROAD", result.Header);
        Assert.Equal("WVWZZZ1KZAW000001", result.Vin);
        Assert.Equal(24534L, result.Mileage);
        Assert.Equal("miles", result.MileageUnit);
        // The lines are read exactly as before.
        Assert.Equal(6, result.Lines.Count);
    }

    /// <summary>A report with no header, VIN or odometer states none of them.</summary>
    [Fact]
    public void AReportThatPrintsNoneStatesNone()
    {
        var result = Parse(AudatexEstimateFixture.Build());

        Assert.Null(result.Header);
        Assert.Null(result.Vin);
        Assert.Null(result.Mileage);
        Assert.Null(result.MileageUnit);
    }

    /// <summary>
    /// "Not Known" is no reading; a reading with no unit is in miles
    /// and one in kilometres keeps its unit; a word in the Model Specs column
    /// beside an empty value is never read as the value.
    /// </summary>
    [Theory]
    [InlineData("not-known", "Not Known", null, null)]
    [InlineData("no-unit", "34277", 34277L, "miles")]
    [InlineData("km", "51200 km", 51200L, "kilometres")]
    [InlineData("kms", "51200 kms", 51200L, "kilometres")]
    [InlineData("zero", "0 miles", null, null)]
    public void ReadsTheOdometerAsPrinted(string name, string odometer, long? mileage, string? unit)
    {
        Assert.NotEmpty(name);
        var result = Parse(AudatexEstimateFixture.Build(odometer: odometer, vin: string.Empty));

        Assert.Equal(mileage, result.Mileage);
        Assert.Equal(unit, result.MileageUnit);
        Assert.Null(result.Vin);
    }

    /// <summary>A VIN the report prints twice differently is not returned; the same one twice is.</summary>
    [Theory]
    [InlineData("WVWZZZ1KZAW000001", "WVWZZZ1KZAW000001")]
    [InlineData("WVWZZZ1KZAW000002", null)]
    public void AVinPrintedTwiceIsReturnedOnlyWhenTheyAgree(string secondVin, string? expected)
    {
        var result = Parse(AudatexEstimateFixture.Build(vin: "WVWZZZ1KZAW000001", secondVin: secondVin));

        Assert.Equal(expected, result.Vin);
    }

    [Fact]
    public void RejectsAPdfThatIsNotAnAudatexReport()
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);
        page.AddText("A letter about something else entirely.", 9, new PdfPoint(20, 400), font);

        var rejection = Assert.Throws<EstimateParseRejectedException>(
            () => Parse(builder.Build()));
        Assert.Contains("exactly one supported estimate provider", rejection.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsBytesThatAreNotAPdf()
    {
        var rejection = Assert.Throws<EstimateParseRejectedException>(
            () => Parse("not a pdf"u8.ToArray()));
        Assert.Contains("could not be read as a PDF", rejection.Message, StringComparison.Ordinal);
    }
}
