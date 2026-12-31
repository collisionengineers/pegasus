using System.Globalization;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using static Pegasus.Infrastructure.Assessment.PdfEstimateDocumentParser;

namespace Pegasus.Infrastructure.Assessment;

/// <summary>
/// Deterministic parser for the Audatex full-report estimate PDF.
///
/// The format prints tables whose numeric column (work units, prices) sits on
/// its own text baseline roughly one point below the description row, so
/// line-flattening text extraction mis-associates values with rows — exactly
/// the wrong-money hazard this parser exists to avoid. It therefore works on
/// word coordinates: words are grouped into visual rows by baseline, each
/// numeric value row is paired with the single description row within a
/// tolerance far smaller than the row pitch, and any ambiguity rejects the
/// whole import. A line value's "*" mark is dropped whether it prints as
/// its own word or joined to the value ("3.0*").
///
/// Fail-closed verification: the document prints its own section totals
/// (labour and paint "Total Work Units", the parts "Sub Total", the extras
/// "Total Extras"). Parsed lines must reproduce those sums exactly or the
/// import is rejected — no partial or silently dropped line can survive,
/// because a dropped costed line breaks its section's sum.
///
/// Under its "Sub Total" a current report prints the parts footer:
/// "Deduction from RRP (N %)", "Sundry Parts" and "Total Parts".
/// The Sub Total less the deduction, to the penny, plus the sundry amount
/// must be the printed Total Parts; the sundry amount lands as one more
/// parts line and the deduction as the estimate's parts discount.
/// An older report prints no footer and imports on its Sub Total alone.
///
/// A LABOUR line whose description starts "Specialist" is Specialist by
/// hours.
///
/// A description gathers the continuation rows printed under its line, so an
/// operation's "INCLUDES:" list can run past what a line holds. It is cut at
/// <see cref="AssessmentPolicy.MaximumEstimateLineDescriptionLength"/>, as a
/// Glass's note is cut at its own length; the kept PDF prints it whole
/// (operator, 31 December 2026).
///
/// Each LABOUR and PAINT WORK heading prints its own time basis
/// ("Time Basis 10 WU = 1 HR"; 12 for some makes' labour). Printed work
/// units are checked against the section total as printed, then divided by
/// that basis so every line carries hours; a section without a readable
/// basis rejects the import. Paint time is paint hours, and the printed
/// "Total Paint And Material Cost" lands on the first paint line.
///
/// The same heading rows print the rate per hour ("Price = £103.06/HR").
/// The LABOUR heading's rate, or PAINT WORK's when LABOUR prints none, is
/// returned as <see cref="ParsedEstimate.LabourRate"/>; it only picks the
/// labour-rate card a new spec starts on, and a rate that is absent
/// or unreadable is none, never a refusal.
///
/// Those same printed totals are returned as
/// <see cref="ParsedEstimate.SourceTotals"/>, the parts total being Total
/// Parts when the footer prints it. They are the document's own
/// arithmetic and never overrule <see cref="EstimateTotals"/>, which costs
/// the estimate from the rows at Pegasus's own rate, discounts and VAT
/// categories; the import does not store them.
///
/// Page one names the company that produced the report above its
/// "Assessment Number:" row ("TEL: COLLISION ENGINEERS" or a garage's name
/// and address), and its vehicle details print "VIN Number:" and
/// "Odometer:" ("24534 miles", or "Not Known"). They are returned as
/// <see cref="ParsedEstimate.Header"/>, <see cref="ParsedEstimate.Vin"/> and
/// <see cref="ParsedEstimate.Mileage"/>, and a VIN or reading the report
/// prints twice differently is not returned.
///
/// The invoice form is the print with a "Claim Reference:" row and no
/// "Assessment Number:" or "Version:" row. That row closes each page's
/// header block and, with its "Created:" date, names the document. Its
/// Calculation block prints the paint and material total ("Total
/// Paint/Materials Costs") and each section's money ("Total
/// Panel/Mechanical", "Total Paintwork") where a full report prints a rate;
/// the rate is worked out from that money and the section's printed hours.
/// Everything else is read and reconciled as on a full report.
///
/// The Calculation block's Additional Costs list (the rows between its
/// "Additional Costs" heading and "Total Additional Costs") is read by that
/// structure, not by any one label. Its "Cost of Specialist" row is the
/// Extras total already imported; every other row above zero is one fixed
/// Specialist line named as printed. When the block prints "Grand Total Excl
/// VAT", the document's own figures must add up to it: Total Labour, the
/// paint and material total, Total Parts and Total Additional Costs, less an
/// Overall Discount that must be zero, then VAT and Grand Total Incl VAT.
/// Each is checked against what the lines carry, so a money row the reader
/// does not know makes the sum miss and refuses the import rather than
/// leaving the spec short. A report that prints no Grand Total imports as it
/// did before.
/// </summary>
internal static class AudatexEstimatePdfParser
{
    /// <summary>Titles the Draft an import of this document lands as.</summary>
    public const string ProviderName = EstimateFormats.AudatexProvider;

    /// <summary>A value row sits ~1pt below its description row; the row pitch is ~11-12pt.</summary>
    private const double ValuePairingTolerance = 3.5;

    /// <summary>
    /// Rows above this are the repeating page header block, below the lower
    /// bound the footer. The header's height varies with the trader's address
    /// (a longer address pushes "Version:" below this line), so the header
    /// also ends at each page's own "Version:" row: the page's body is what
    /// prints under it.
    /// </summary>
    private const double PageBodyTop = 720;
    private const double PageBodyBottom = 30;

    /// <summary>
    /// The vehicle details print their values from about x 159 and the Model
    /// Specs column from about x 298, on the same rows, so a word right of
    /// this is the specs column's, never a value: an empty VIN is not read
    /// from the specs printed beside it.
    /// </summary>
    private const double VehicleValueColumnEnd = 250;

    internal static ParsedEstimate Parse(IReadOnlyList<VisualRow> rows)
    {
        var invoiceForm = rows.Any(IsClaimReferenceRow)
            && !rows.Any(IsVersionRow)
            && !rows.Any(IsAssessmentNumberRow);
        var headerEnds = rows
            .Where(row => invoiceForm ? IsClaimReferenceRow(row) : IsVersionRow(row))
            .GroupBy(row => row.Page)
            .ToDictionary(group => group.Key, group => group.Max(row => row.Y));
        var reader = new ReportReader(headerEnds, invoiceForm);
        foreach (var row in invoiceForm ? WithAmountsOnTheirLabels(rows) : rows)
        {
            reader.Read(row);
        }

        var parsed = reader.Complete();
        var vins = rows.SelectMany(VinsOn).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        var readings = rows.SelectMany(ReadingsOn).Distinct().Take(2).ToArray();
        return parsed with
        {
            Header = HeaderText(rows),
            Vin = vins.Length == 1 ? vins[0] : null,
            Mileage = readings.Length == 1 ? readings[0].Reading : null,
            MileageUnit = readings.Length == 1 ? readings[0].Unit : null,
        };
    }

    /// <summary>
    /// The text page one prints above its "Assessment Number:" row, in
    /// reading order: the company that produced the report. Null when
    /// nothing prints there.
    /// </summary>
    private static string? HeaderText(IReadOnlyList<VisualRow> rows)
    {
        var identity = rows
            .Where(IsAssessmentNumberRow)
            .OrderBy(row => row.Page)
            .ThenByDescending(row => row.Y)
            .FirstOrDefault();
        if (identity is null)
        {
            return null;
        }

        var header = string.Join(
            ' ',
            rows.Where(row => row.Page == identity.Page && row.Y > identity.Y)
                .OrderByDescending(row => row.Y)
                .Select(row => row.JoinedText.Trim())
                .Where(text => text.Length > 0));
        return header.Length == 0 ? null : header;
    }

    private static bool IsAssessmentNumberRow(VisualRow row)
    {
        for (var index = 1; index < row.Words.Count; index++)
        {
            if (row.Words[index].Text == "Number:" && row.Words[index - 1].Text == "Assessment")
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The value after each "VIN Number:" on the row.</summary>
    private static IEnumerable<string> VinsOn(VisualRow row)
    {
        for (var index = 0; index < row.Words.Count - 2; index++)
        {
            if (row.Words[index].Text == "VIN"
                && row.Words[index + 1].Text == "Number:"
                && row.Words[index + 2].X < VehicleValueColumnEnd)
            {
                yield return row.Words[index + 2].Text.ToUpperInvariant();
            }
        }
    }

    /// <summary>
    /// The reading after each "Odometer:" on the row, with the unit printed
    /// after it, or miles when the next word is not a unit. "Not
    /// Known" and zero are no reading.
    /// </summary>
    private static IEnumerable<(long Reading, string Unit)> ReadingsOn(VisualRow row)
    {
        for (var index = 0; index < row.Words.Count - 1; index++)
        {
            if (row.Words[index].Text != "Odometer:"
                || row.Words[index + 1].X >= VehicleValueColumnEnd
                || !long.TryParse(
                    row.Words[index + 1].Text,
                    NumberStyles.AllowThousands | NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture,
                    out var reading)
                || reading == 0)
            {
                continue;
            }

            var stated = index + 2 < row.Words.Count
                && row.Words[index + 2].X < VehicleValueColumnEnd
                && CaseOdometer.TryParseUnit(row.Words[index + 2].Text, out var unit)
                    ? CaseOdometer.Format(unit)
                    : null;
            yield return (reading, CaseOdometer.UnitOf(reading, stated)!);
        }
    }

    /// <summary>The "Version:" row that closes each page's repeating header block.</summary>
    private static bool IsVersionRow(VisualRow row) =>
        row.Words.Count > 1
        && row.Words[0].Text == "Version:"
        && row.Words[1].X < 400;

    /// <summary>
    /// The "Claim Reference:" row that closes each page's repeating header
    /// block on the invoice form, which prints no "Version:" row.
    /// </summary>
    private static bool IsClaimReferenceRow(VisualRow row) =>
        row.Words.Count > 1
        && row.Words[0].Text == "Claim"
        && row.Words[1].Text == "Reference:";

    /// <summary>
    /// The invoice form's Calculation labels that take an amount printed just
    /// above them and do not start "Total ".
    /// </summary>
    private static readonly HashSet<string> AmountAboveLabels = new(StringComparer.Ordinal)
    {
        "Overall Discount",
        "Repair Grand Total Excl VAT",
        "Grand Total Excl VAT",
        "VAT",
        "Grand Total Incl VAT",
    };

    /// <summary>
    /// The invoice form prints some totals' amounts alone on a baseline
    /// about a point above their label ("Total Extras", the Calculation
    /// block's totals), where a full report prints a line's value one
    /// baseline below its line. Each such amount is joined to its label's
    /// row before the rows are read, so it is read as that total's and is
    /// never matched to a line. Rows arrive top of page first, so the label
    /// is the next row on the same page. An amount may print signed
    /// ("-£0.00" for Overall Discount).
    /// </summary>
    private static List<VisualRow> WithAmountsOnTheirLabels(IReadOnlyList<VisualRow> rows)
    {
        var joined = new List<VisualRow>(rows.Count);
        var index = 0;
        while (index < rows.Count)
        {
            var row = rows[index];
            var label = index + 1 < rows.Count ? rows[index + 1] : null;
            if (label is not null
                && label.Page == row.Page
                && row.Y - label.Y is > 0d and <= ValuePairingTolerance
                && row.Words.Count == 1
                && ParseAmount(row.Words[0].Text.TrimStart('-')) is not null
                && (label.JoinedText.StartsWith("Total ", StringComparison.Ordinal)
                    || AmountAboveLabels.Contains(label.JoinedText))
                && label.Words.All(word => ParseAmount(word.Text) is null))
            {
                var amount = row.Words[0];
                joined.Add(label with
                {
                    Words = [.. label.Words, amount],
                    JoinedText = $"{label.JoinedText} {amount.Text}",
                });
                index += 2;
                continue;
            }
            joined.Add(row);
            index++;
        }
        return joined;
    }

    /// <summary>
    /// Reads a printed amount ("16.2", "£1,843.49") strictly; anything
    /// else returns null so the caller rejects instead of guessing.
    /// </summary>
    private static decimal? ParseAmount(string text)
    {
        var cleaned = text.TrimStart('£').Replace(",", "", StringComparison.Ordinal);
        return decimal.TryParse(
            cleaned,
            NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture,
            out var amount) && amount >= 0
            ? amount
            : null;
    }

    private enum Section
    {
        None,
        Labour,
        Paint,
        Parts,
        Extras,
        Materials,

        /// <summary>The Calculation block.</summary>
        Calculation,
        Ignored,
    }

    /// <summary>One table row still waiting for its value row (or confirmed valueless).</summary>
    private sealed class PendingLine
    {
        public required double Y { get; init; }

        public required string? GuideCode { get; init; }

        public required string Description { get; set; }

        public string? PartNumber { get; init; }

        public string? Betterment { get; init; }

        public decimal? Value { get; set; }
    }

    private sealed class SectionState
    {
        public double? DescriptionX { get; set; }

        public double? PartNumberX { get; set; }

        public double? BettermentX { get; set; }

        public double? ValueZoneX { get; set; }

        public bool Closed { get; set; }

        public decimal? PrintedTotal { get; set; }

        /// <summary>The work units to the hour its heading prints; labour and paint only.</summary>
        public int? UnitsPerHour { get; set; }

        /// <summary>The rate per hour its heading prints, when readable; labour and paint only.</summary>
        public decimal? RatePerHour { get; set; }

        public List<EstimateLineInput> Lines { get; } = [];

        public List<decimal> Values { get; } = [];
    }

    private sealed class ReportReader(IReadOnlyDictionary<int, double> headerEnds, bool invoiceForm)
    {
        private readonly Dictionary<Section, SectionState> sections = new()
        {
            [Section.Labour] = new(),
            [Section.Paint] = new(),
            [Section.Parts] = new(),
            [Section.Extras] = new(),
        };

        private Section current = Section.None;
        private PendingLine? pending;

        /// <summary>
        /// A description-only row is ambiguous when it arrives: it is either
        /// continuation text under the previous line, or a new line whose
        /// value is printed on the next baseline. It is held here and
        /// resolved by the following row — a value row promotes it to a
        /// line; anything else folds it into the previous line's text.
        /// </summary>
        private PendingLine? bare;
        private string? assessmentNumber;
        private string? documentVersion;
        private string? claimReference;
        private string? created;
        private decimal? panelMechanical;
        private decimal? paintwork;
        private decimal? paintMaterials;
        private decimal? partsDeductionPercent;
        private decimal? partsSundry;
        private decimal? partsTotal;
        private bool sawAudatexFooter;

        // The Calculation block's totals and its Additional Costs list.
        private VisualRow? calculationLabel;
        private VisualRow? calculationSplitAmount;
        private bool inAdditionalCosts;
        private bool sawAdditionalCostsHeading;
        private readonly List<(string Label, decimal Amount)> additionalCosts = [];
        private decimal? calculationLabour;
        private decimal? calculationParts;
        private decimal? calculationPaintMaterial;
        private decimal? totalAdditionalCosts;
        private decimal? overallDiscount;
        private decimal? grandTotalNet;
        private decimal? vatAmount;
        private decimal? vatPercent;
        private decimal? grandTotalGross;
        private decimal? printedPanelMechanical;
        private decimal? printedPaintwork;

        // The block's first unreadable or repeated row. It refuses the import
        // only when the block prints a Grand Total: a report that prints none
        // imports as before (operator, 15 December 2026).
        private EstimateParseRejectedException? calculationRefusal;

        public void Read(VisualRow row)
        {
            if (row.Words.Count == 0)
            {
                return;
            }

            CaptureIdentity(row);
            if (row.JoinedText.StartsWith("Audatex System", StringComparison.Ordinal))
            {
                sawAudatexFooter = true;
            }
            if (row.Y is > PageBodyTop or < PageBodyBottom
                || (headerEnds.TryGetValue(row.Page, out var headerEnd) && row.Y >= headerEnd))
            {
                return;
            }
            if (TrySwitchSection(row))
            {
                return;
            }
            if (current == Section.Materials)
            {
                CaptureMaterials(row);
                return;
            }
            if (current == Section.Calculation)
            {
                CaptureCalculation(row);
                return;
            }
            if (current == Section.Parts && sections[current].Closed)
            {
                CapturePartsFooter(row);
                return;
            }
            if (current is Section.None or Section.Ignored || sections[current].Closed)
            {
                return;
            }

            var state = sections[current];
            if (TryCloseWithTotal(row, state))
            {
                return;
            }
            if (TryCaptureColumnAnchors(row, state))
            {
                return;
            }
            if (state.DescriptionX is null)
            {
                // Rows before the section's column headings carry no lines.
                return;
            }
            if (TryAttachValueRow(row, state))
            {
                return;
            }

            ReadLineRow(row, state);
        }

        public ParsedEstimate Complete()
        {
            var lastState = sections.GetValueOrDefault(current);
            ResolveBare(lastState);
            FlushPending(lastState);
            FlushCalculationLabel();
            if (!sawAudatexFooter || sections.Values.All(state => state.Lines.Count == 0))
            {
                throw new EstimateParseRejectedException(
                    "This file was not recognized as an Audatex estimate report, so nothing was imported.");
            }
            // The invoice form prints no assessment number or version; its
            // claim reference and created date name the document instead.
            var identity = invoiceForm
                ? (claimReference is null || created is null ? null : $"{claimReference} {created}")
                : (assessmentNumber is null || documentVersion is null ? null : $"{assessmentNumber} {documentVersion}");
            if (identity is null)
            {
                throw new EstimateParseRejectedException(
                    "The estimate's assessment number and version could not be read, so nothing was imported.");
            }

            VerifySection(Section.Labour, "labour");
            VerifySection(Section.Paint, "paint");
            VerifySection(Section.Parts, "parts");
            var discounts = VerifyPartsFooter();
            VerifySection(Section.Extras, "specialist charges");
            VerifyGrandTotal();
            var additionalLines = AdditionalCostLines();
            PlaceMaterials();
            sections[Section.Labour].RatePerHour ??= DerivedRate(Section.Labour, panelMechanical);
            sections[Section.Paint].RatePerHour ??= DerivedRate(Section.Paint, paintwork);

            var lines = sections[Section.Labour].Lines
                .Concat(sections[Section.Paint].Lines)
                .Concat(sections[Section.Parts].Lines)
                .Concat(sections[Section.Extras].Lines)
                .Concat(additionalLines)
                .Select(WithDescriptionCut)
                .ToArray();
            if (lines.Length > AssessmentPolicy.MaximumEstimateLines)
            {
                throw new EstimateParseRejectedException(
                    $"The estimate carries more than {AssessmentPolicy.MaximumEstimateLines} lines, so nothing was imported.");
            }

            return new ParsedEstimate(
                identity,
                lines,
                ProviderName,
                RepairSpecificationSourceRoute.AudatexPdf,
                new EstimateSourceTotals(
                    Parts: partsTotal ?? sections[Section.Parts].PrintedTotal,
                    PanelWorkUnits: InHours(Section.Labour, sections[Section.Labour].PrintedTotal),
                    PaintWorkUnits: InHours(Section.Paint, sections[Section.Paint].PrintedTotal),
                    Materials: paintMaterials,
                    Specialist: grandTotalNet is null
                        ? sections[Section.Extras].PrintedTotal
                        : totalAdditionalCosts ?? sections[Section.Extras].PrintedTotal,
                    Net: grandTotalNet,
                    Vat: grandTotalNet is null ? null : vatAmount,
                    Gross: grandTotalNet is null ? null : grandTotalGross),
                Discounts: discounts,
                LabourRate: sections[Section.Labour].RatePerHour ?? sections[Section.Paint].RatePerHour);
        }

        /// <summary>
        /// The line with its description cut to what a line holds. The cut is
        /// made once the lines are complete: a continuation row can still be
        /// joined to a line after it is emitted. It moves no money, as a
        /// description's rows carry none.
        /// </summary>
        private static EstimateLineInput WithDescriptionCut(EstimateLineInput line) =>
            line.Description is { Length: > AssessmentPolicy.MaximumEstimateLineDescriptionLength } whole
                ? line with
                {
                    Description = AssessmentPolicy.CutEstimateLineText(
                        whole, AssessmentPolicy.MaximumEstimateLineDescriptionLength),
                }
                : line;

        /// <summary>
        /// The rows the closed PARTS section prints under its "Sub Total".
        /// On every corpus report each label shares its baseline with
        /// its amount, so the amount is the row's last word, and the footer
        /// may run onto the next page. Any other row there is not a line.
        /// </summary>
        private void CapturePartsFooter(VisualRow row)
        {
            var text = row.JoinedText;
            if (text.StartsWith("Deduction from RRP", StringComparison.Ordinal))
            {
                const string label = "Deduction from RRP";
                if (partsDeductionPercent is not null)
                {
                    throw MoreThanOneFooterRow(label);
                }
                // The deduction prints as a negative amount ("-£22.10").
                var amount = row.Words[^1].Text;
                _ = ParseAmount(amount.StartsWith('-') ? amount[1..] : amount) ?? throw UnreadableFooterRow(label);
                partsDeductionPercent = ReadPercent(text) ?? throw UnreadableFooterRow(label);
            }
            else if (text.StartsWith("Sundry Parts", StringComparison.Ordinal))
            {
                const string label = "Sundry Parts";
                if (partsSundry is not null)
                {
                    throw MoreThanOneFooterRow(label);
                }
                partsSundry = ParseAmount(row.Words[^1].Text) ?? throw UnreadableFooterRow(label);
            }
            else if (text.StartsWith("Total Parts", StringComparison.Ordinal))
            {
                const string label = "Total Parts";
                if (partsTotal is not null)
                {
                    throw MoreThanOneFooterRow(label);
                }
                partsTotal = ParseAmount(row.Words[^1].Text) ?? throw UnreadableFooterRow(label);
            }
        }

        private static EstimateParseRejectedException MoreThanOneFooterRow(string label) =>
            new($"The estimate prints more than one {label} row, so nothing was imported.");

        private static EstimateParseRejectedException UnreadableFooterRow(string label) =>
            new($"The estimate's {label} row could not be read as an amount, so nothing was imported.");

        /// <summary>
        /// The percentage a "Deduction from RRP (5 %)" row prints in its
        /// parentheses, to the two places a parts discount fraction keeps.
        /// </summary>
        private static decimal? ReadPercent(string text)
        {
            var open = text.IndexOf('(', StringComparison.Ordinal);
            var close = text.IndexOf(')', StringComparison.Ordinal);
            if (open < 0 || close < open)
            {
                return null;
            }
            var inner = text[(open + 1)..close].Trim();
            return inner.EndsWith('%')
                && decimal.TryParse(
                    inner[..^1].Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var percent)
                && percent <= 100m
                && decimal.Round(percent, 2) == percent
                ? percent
                : null;
        }

        /// <summary>
        /// A report that prints Total Parts must reconcile with it: the Sub
        /// Total less its deduction from RRP, to the penny, plus the sundry
        /// amount. The sundry amount then lands as one more parts line,
        /// after the Sub Total check over the printed lines, and the deduction
        /// is returned as the estimate's parts discount. A footer row
        /// without Total Parts cannot be reconciled and rejects the import.
        /// </summary>
        private EstimateDiscounts? VerifyPartsFooter()
        {
            var parts = sections[Section.Parts];
            if (parts.Lines.Count == 0)
            {
                return null;
            }
            if (partsTotal is not { } total)
            {
                if (partsDeductionPercent is not null || partsSundry is not null)
                {
                    throw new EstimateParseRejectedException(
                        "The document's own total for its parts lines could not be found, so nothing was imported.");
                }
                return null;
            }

            var deduction = partsDeductionPercent ?? 0m;
            var sundry = partsSundry ?? 0m;
            var deducted = decimal.Round(
                parts.PrintedTotal!.Value * (1m - (deduction / 100m)), 2, MidpointRounding.AwayFromZero);
            if (deducted + sundry != total)
            {
                throw new EstimateParseRejectedException(
                    "The parts lines do not add up to the document's own printed total, so nothing was imported.");
            }
            if (sundry > 0m)
            {
                parts.Lines.Add(new(
                    "new_part", null, "Sundry Parts",
                    WorkUnits: null, Price: sundry, Unpriced: false,
                    PartNumber: null, Betterment: null,
                    EvidenceLabel: "case", Justification: null,
                    SourceRowIdentity: string.Create(
                        CultureInfo.InvariantCulture, $"parts:{parts.Lines.Count + 1}")));
            }
            return deduction > 0m
                ? new EstimateDiscounts(Parts: deduction / 100m, Materials: 0m, Specialist: 0m, Overall: 0m)
                : null;
        }

        /// <summary>
        /// The estimate's materials total sits on the first paint line, as
        /// every repair spec carries materials on its lines (v28 P48); with no
        /// paint line, one "Paint materials" line carries it.
        /// </summary>
        private void PlaceMaterials()
        {
            if (paintMaterials is not { } materials || materials == 0m)
            {
                return;
            }

            var paint = sections[Section.Paint].Lines;
            if (paint.Count > 0)
            {
                paint[0] = paint[0] with { Materials = materials };
                return;
            }
            paint.Add(new(
                "paint_prep", null, "Paint materials",
                WorkUnits: null, Price: null, Unpriced: false,
                PartNumber: null, Betterment: null,
                EvidenceLabel: "case", Justification: null,
                Materials: materials, SourceRowIdentity: "materials:1"));
        }

        /// <summary>
        /// The one "Total Paint And Material Cost" row of the MATERIAL COST
        /// section; its component rows are not lines.
        /// </summary>
        private void CaptureMaterials(VisualRow row)
        {
            if (row.JoinedText.StartsWith("Total Paint And Material Cost", StringComparison.Ordinal))
            {
                CapturePaintMaterials(row);
            }
        }

        /// <summary>
        /// The Calculation block. The paint and material total ("Total
        /// Paint/Materials Costs" on the invoice form, or "Paint Material
        /// Costs" on a full report whose assessor set a fixed cost with no
        /// MATERIAL COST section) is placed as Total Paint And Material Cost
        /// is; "Total Panel/Mechanical" and "Total Paintwork" give the money
        /// labour and paint rates are worked out from by
        /// <see cref="DerivedRate"/> when a heading prints no rate. The rows
        /// indented under "Additional Costs" are its Additional Costs list,
        /// and the block's totals are kept for <see cref="VerifyGrandTotal"/>.
        /// Any other row ("Fixed", "Excess", the date) is not read; a money row
        /// among them makes the Grand Total miss.
        ///
        /// A full report prints an indented row's amount in a larger font on
        /// its own baseline about a point below the label ("Total
        /// Panel/Mechanical", then "£1,264.00"; "VAT @ 20 %", then its VAT),
        /// where the margin rows share one baseline with theirs. An indented
        /// row with no amount is therefore held until the next row: a lone
        /// amount within <see cref="ValuePairingTolerance"/> below it is its
        /// amount; anything else leaves the label to be read alone.
        /// </summary>
        private void CaptureCalculation(VisualRow row)
        {
            if (calculationSplitAmount is { } split)
            {
                calculationSplitAmount = null;
                var amount = split.Words[^1];
                if (row.Page == split.Page
                    && split.Y - row.Y is >= 8d and <= 15d
                    && row.Words.Count == 1
                    && Math.Abs(row.Words[0].X - amount.X) <= 1d
                    && row.Words[0].Text.Length == 1
                    && row.Words[0].Text[0] is >= '0' and <= '9')
                {
                    var whole = amount with { Text = amount.Text + row.Words[0].Text };
                    ReadCalculationRow(split with
                    {
                        Words = [.. split.Words.Take(split.Words.Count - 1), whole],
                        JoinedText = split.JoinedText + row.Words[0].Text,
                    }, joinedBelow: true);
                    return;
                }
                ReadCalculationRow(split, joinedBelow: true);
            }
            if (calculationLabel is { } label)
            {
                calculationLabel = null;
                if (row.Page == label.Page
                    && label.Y - row.Y is > 0d and <= ValuePairingTolerance
                    && row.Words.Count == 1
                    && ParseAmount(row.Words[0].Text) is not null)
                {
                    var amount = row.Words[0];
                    var joined = label with
                    {
                        Y = row.Y,
                        Words = [.. label.Words, amount],
                        JoinedText = $"{label.JoinedText} {amount.Text}",
                    };
                    // Some reports wrap the final pence digit to the next
                    // line in the same money column. Hold only this precise
                    // shape; the printed totals still have to reconcile.
                    if (inAdditionalCosts && amount.Text.StartsWith('£')
                        && amount.Text.Length >= 4 && amount.Text[^2] == '.'
                        && amount.Text[^1] is >= '0' and <= '9')
                        calculationSplitAmount = joined;
                    else
                        ReadCalculationRow(joined, joinedBelow: true);
                    return;
                }
                ReadCalculationRow(label);
            }
            if (row.Words[0].X >= CalculationIndent && ParseAmount(row.Words[^1].Text) is null)
            {
                calculationLabel = row;
                return;
            }
            ReadCalculationRow(row);
        }

        /// <summary>
        /// A held indented label with no amount after it is read on its own,
        /// as it would have been before.
        /// </summary>
        private void FlushCalculationLabel()
        {
            if (calculationSplitAmount is { } split)
            {
                calculationSplitAmount = null;
                ReadCalculationRow(split, joinedBelow: true);
            }
            if (calculationLabel is { } label)
            {
                calculationLabel = null;
                ReadCalculationRow(label);
            }
        }

        /// <summary>
        /// One Calculation row, with its amount as its last word where it has
        /// one. Only "Grand Total Excl VAT" refuses here; every other row the
        /// reconciliation reads keeps its first refusal for
        /// <see cref="VerifyGrandTotal"/>. <paramref name="joinedBelow"/> is a
        /// full report's indented row joined to the amount printed below it,
        /// which is read for the reconciliation only.
        /// </summary>
        private void ReadCalculationRow(VisualRow row, bool joinedBelow = false)
        {
            var text = row.JoinedText;
            // The list's rows print indented under its heading; a row at the
            // margin (its total, or any other) ends it.
            if (row.Words[0].X < CalculationIndent)
            {
                inAdditionalCosts = false;
            }
            if (text == "Additional Costs")
            {
                if (sawAdditionalCostsHeading)
                {
                    Refuse(MoreThanOneFooterRow("Additional Costs"));
                }
                sawAdditionalCostsHeading = true;
                inAdditionalCosts = true;
            }
            else if (inAdditionalCosts && row.Words[0].X >= CalculationIndent)
            {
                CaptureAdditionalCost(row);
            }
            else if (text.StartsWith("Total Additional Costs", StringComparison.Ordinal))
            {
                inAdditionalCosts = false;
                Keep(ref totalAdditionalCosts, row, "Total Additional Costs");
            }
            else if (text.StartsWith("Total Paint/Materials Costs", StringComparison.Ordinal)
                || text.StartsWith("Paint Material Costs", StringComparison.Ordinal))
            {
                CapturePaintMaterials(row);
            }
            else if (text.StartsWith("Total Paint/Material", StringComparison.Ordinal))
            {
                // A standard full report's own row for the MATERIAL COST total.
                Keep(ref calculationPaintMaterial, row, "Total Paint/Material");
            }
            else if (text.StartsWith("Total Panel/Mechanical", StringComparison.Ordinal))
            {
                Keep(ref printedPanelMechanical, row, "Total Panel/Mechanical");
                if (!joinedBelow)
                {
                    // The rate's money, as before: an unreadable amount is no
                    // rate, never a refusal.
                    panelMechanical ??= ParseAmount(row.Words[^1].Text);
                }
            }
            else if (text.StartsWith("Total Paintwork", StringComparison.Ordinal))
            {
                Keep(ref printedPaintwork, row, "Total Paintwork");
                if (!joinedBelow)
                {
                    paintwork ??= ParseAmount(row.Words[^1].Text);
                }
            }
            else if (text.StartsWith("Total Labour", StringComparison.Ordinal))
            {
                Keep(ref calculationLabour, row, "Total Labour");
            }
            else if (text.StartsWith("Total Parts", StringComparison.Ordinal))
            {
                Keep(ref calculationParts, row, "Total Parts");
            }
            else if (text.StartsWith("Overall Discount", StringComparison.Ordinal))
            {
                // Printed signed, as the parts deduction is ("-£0.00").
                Keep(ref overallDiscount, row, "Overall Discount", signed: true);
            }
            else if (text.StartsWith("Grand Total Excl VAT", StringComparison.Ordinal))
            {
                grandTotalNet = Once(grandTotalNet, row, "Grand Total Excl VAT");
            }
            else if (text.StartsWith("Grand Total Incl VAT", StringComparison.Ordinal))
            {
                Keep(ref grandTotalGross, row, "Grand Total Incl VAT");
            }
            else if (text == "VAT" || text.StartsWith("VAT ", StringComparison.Ordinal))
            {
                Keep(ref vatAmount, row, "VAT");
                vatPercent ??= ReadVatPercent(row);
            }
        }

        /// <summary>Keeps the block's first refusal.</summary>
        private void Refuse(EstimateParseRejectedException refusal) => calculationRefusal ??= refusal;

        /// <summary>
        /// The row's last word as the target's one amount. A second such row,
        /// or an unreadable amount, keeps a refusal and leaves the first.
        /// </summary>
        private void Keep(ref decimal? target, VisualRow row, string label, bool signed = false)
        {
            if (target is not null)
            {
                Refuse(MoreThanOneFooterRow(label));
                return;
            }
            var amount = row.Words[^1].Text;
            target = ParseAmount(signed && amount.StartsWith('-') ? amount[1..] : amount);
            if (target is null)
            {
                Refuse(UnreadableFooterRow(label));
            }
        }

        /// <summary>
        /// One row of the Additional Costs list: its label, then its amount
        /// as the row's last word. A row whose amount cannot be read, or a
        /// label printed twice, keeps a refusal.
        /// </summary>
        private void CaptureAdditionalCost(VisualRow row)
        {
            if (row.Words.Count < 2 || ParseAmount(row.Words[^1].Text) is not { } amount)
            {
                Refuse(UnreadableFooterRow("Additional Costs"));
                return;
            }
            var name = string.Join(' ', row.Words.Take(row.Words.Count - 1).Select(word => word.Text));
            if (additionalCosts.Any(item => item.Label == name))
            {
                Refuse(MoreThanOneFooterRow(name));
                return;
            }
            additionalCosts.Add((name, amount));
        }

        /// <summary>The row's last word as its one amount; a second such row, or an unreadable amount, refuses.</summary>
        private static decimal Once(decimal? already, VisualRow row, string label)
        {
            if (already is not null)
            {
                throw MoreThanOneFooterRow(label);
            }
            return ParseAmount(row.Words[^1].Text) ?? throw UnreadableFooterRow(label);
        }

        /// <summary>
        /// The N of a "VAT @ N %" row; none when the row prints no "@" (the
        /// invoice form's bare "VAT"). An "@" without a readable percent keeps
        /// a refusal.
        /// </summary>
        private decimal? ReadVatPercent(VisualRow row)
        {
            for (var index = 0; index < row.Words.Count; index++)
            {
                if (row.Words[index].Text != "@")
                {
                    continue;
                }
                if (index + 1 < row.Words.Count
                    && decimal.TryParse(
                        row.Words[index + 1].Text.TrimEnd('%'),
                        NumberStyles.AllowDecimalPoint,
                        CultureInfo.InvariantCulture,
                        out var percent))
                {
                    return percent;
                }
                Refuse(UnreadableFooterRow("VAT"));
                return null;
            }
            return null;
        }

        /// <summary>
        /// The Additional Costs list as lines. Its "Cost of Specialist" row is
        /// the Extras total, already imported as the Extras lines, and adds no
        /// line; every other row above zero is one fixed Specialist line named
        /// as printed (operator, 15 December 2026). A report that prints no
        /// Grand Total imports as before, without them.
        /// </summary>
        private List<EstimateLineInput> AdditionalCostLines()
        {
            var lines = new List<EstimateLineInput>();
            if (grandTotalNet is null)
            {
                return lines;
            }
            foreach (var (label, amount) in additionalCosts)
            {
                if (label == CostOfSpecialist || amount == 0m)
                {
                    continue;
                }
                lines.Add(new(
                    "specialist_fixed", null, label,
                    WorkUnits: null, Price: amount, Unpriced: false,
                    PartNumber: null, Betterment: null,
                    EvidenceLabel: "case", Justification: null,
                    SourceRowIdentity: string.Create(
                        CultureInfo.InvariantCulture, $"additional:{lines.Count + 1}")));
            }
            return lines;
        }

        private const string CostOfSpecialist = "Cost of Specialist";

        /// <summary>
        /// The Calculation block prints its headings and totals at the left
        /// margin (x about 20) and the rows under them indented (x 159 and
        /// more).
        /// </summary>
        private const double CalculationIndent = 40;

        /// <summary>
        /// A Calculation block that prints "Grand Total Excl VAT" must add up
        /// to it from what the lines carry, as the Glass's sheet must
        /// (operator, 15 December 2026: the same refusal sentence):
        /// <list type="bullet">
        /// <item>no row the block's totals are read from was unreadable or
        /// printed twice;</item>
        /// <item>the Additional Costs rows add up to Total Additional Costs,
        /// and its Cost of Specialist row (none counts as zero) is Total
        /// Extras; a block with no list prints Total Extras as its
        /// total;</item>
        /// <item>Total Labour is Total Panel/Mechanical plus Total Paintwork
        /// when both print, to within a penny;</item>
        /// <item>its Total Parts is the parts total the parts lines were
        /// reconciled to, and a standard report's Total Paint/Material is the
        /// MATERIAL COST total;</item>
        /// <item>Total Labour, the paint and material total, Total Parts and
        /// Total Additional Costs, less an Overall Discount that is zero (no
        /// line can carry one), are Grand Total Excl VAT to within a
        /// penny;</item>
        /// <item>its VAT at the printed percentage, rounded to the penny, is
        /// the VAT row, and a printed Grand Total Incl VAT is Excl VAT plus a
        /// printed VAT, each to within a penny.</item>
        /// </list>
        /// Those four (Total Labour, Grand Total Excl VAT, VAT and Grand Total
        /// Incl VAT) pass when they are within 1p and anything more is still
        /// refused (operator, 16 December 2026): a print that works a total
        /// from unrounded figures can sit a penny off the rounded rows it
        /// prints above it. Every other check here stays exact.
        /// A report that prints no Grand Total is not checked here, and its
        /// Calculation rows change nothing it imports.
        /// </summary>
        private void VerifyGrandTotal()
        {
            if (grandTotalNet is not { } net)
            {
                return;
            }
            if (calculationRefusal is { } refusal)
            {
                throw refusal;
            }

            var extras = sections[Section.Extras].PrintedTotal ?? 0m;
            var additional = totalAdditionalCosts ?? extras;
            // At most one: a repeated label was refused above.
            var specialist = additionalCosts.Where(item => item.Label == CostOfSpecialist).Sum(item => item.Amount);
            var partsMoney = partsTotal ?? sections[Section.Parts].PrintedTotal ?? 0m;
            var materials = paintMaterials ?? 0m;
            if (calculationLabour is not { } labour
                || (sawAdditionalCostsHeading
                    && (totalAdditionalCosts is null
                        || additionalCosts.Sum(item => item.Amount) != additional
                        || specialist != extras))
                || (!sawAdditionalCostsHeading && additional != extras)
                || (printedPanelMechanical is { } panel && printedPaintwork is { } paint
                    && !WithinAPenny(panel + paint, labour))
                || (calculationParts is { } printedParts && printedParts != partsMoney)
                || (calculationPaintMaterial is { } printedMaterials && printedMaterials != materials)
                || (overallDiscount ?? 0m) != 0m
                || !WithinAPenny(labour + materials + partsMoney + additional, net)
                || (vatAmount is { } vat
                    && vatPercent is { } percent
                    && !WithinAPenny(decimal.Round(net * percent / 100m, 2, MidpointRounding.AwayFromZero), vat))
                || (grandTotalGross is { } gross
                    && (vatAmount is not { } printedVat || !WithinAPenny(net + printedVat, gross))))
            {
                throw new EstimateParseRejectedException(PrintedTotalsDoNotReconcile);
            }
        }

        /// <summary>The 1p the Calculation block's own totals may differ by.</summary>
        private static bool WithinAPenny(decimal worked, decimal printed) =>
            Math.Abs(worked - printed) <= 0.01m;

        /// <summary>The Glass's sheet's sentence, reused (operator, 15 December 2026).</summary>
        private const string PrintedTotalsDoNotReconcile =
            "The document's printed totals do not reconcile; nothing was imported.";

        /// <summary>
        /// The invoice form prints no rate on its headings. A section's rate is
        /// its printed money over its printed hours (Total Work Units over its
        /// time basis), to the penny, and is kept only when it gives that money
        /// back to the penny; otherwise there is no rate, as for a report that
        /// prints none.
        /// </summary>
        private decimal? DerivedRate(Section section, decimal? money)
        {
            var state = sections[section];
            if (money is not { } printed
                || state.UnitsPerHour is null
                || InHours(section, state.PrintedTotal) is not { } hours
                || hours == 0m)
            {
                return null;
            }
            var rate = Math.Round(printed / hours, 2, MidpointRounding.AwayFromZero);
            return rate > 0m && Math.Round(rate * hours, 2, MidpointRounding.AwayFromZero) == printed
                ? rate
                : null;
        }

        private void CapturePaintMaterials(VisualRow row)
        {
            if (paintMaterials is not null)
            {
                throw new EstimateParseRejectedException(
                    "The estimate prints more than one paint and material total, so nothing was imported.");
            }
            paintMaterials = ParseAmount(row.Words[^1].Text)
                ?? throw new EstimateParseRejectedException(
                    "The estimate's paint and material total could not be read as an amount, so nothing was imported.");
        }

        /// <summary>
        /// A printed count of a section's work units as hours, at the
        /// precision an estimate line keeps.
        /// </summary>
        private decimal? InHours(Section section, decimal? printed) => printed is { } units
            ? decimal.Round(units / RequireTimeBasis(section), EstimatePolicy.WorkUnitDecimals, MidpointRounding.AwayFromZero)
            : null;

        private int RequireTimeBasis(Section section) =>
            sections[section].UnitsPerHour
            ?? throw new EstimateParseRejectedException(
                $"The estimate's {(section == Section.Labour ? "labour" : "paint")} time basis could not be read, so nothing was imported.");

        /// <summary>
        /// "Time Basis N WU = 1 HR" on a LABOUR or PAINT WORK heading row;
        /// anything else is no basis, which rejects the section's lines. A
        /// full report prints the basis as separate words and the invoice form
        /// prints "WU=1" as one, so the words after "Basis" are joined a word
        /// at a time until they make the whole basis.
        /// </summary>
        private static int? ReadTimeBasis(VisualRow row)
        {
            for (var index = 0; index + 2 < row.Words.Count; index++)
            {
                if (row.Words[index].Text != "Time" || row.Words[index + 1].Text != "Basis")
                {
                    continue;
                }
                var joined = string.Empty;
                for (var next = index + 2; next < row.Words.Count; next++)
                {
                    joined += row.Words[next].Text;
                    if (TimeBasisOf(joined) is { } units)
                    {
                        return units;
                    }
                }
            }
            return null;
        }

        /// <summary>"10WU=1HR" or "10WU=1HR." as 10; anything else is no basis.</summary>
        private static int? TimeBasisOf(string joined)
        {
            const string perHour = "WU=1HR";
            var at = joined.IndexOf(perHour, StringComparison.Ordinal);
            return at > 0
                && joined[(at + perHour.Length)..] is "" or "."
                && int.TryParse(joined[..at], NumberStyles.None, CultureInfo.InvariantCulture, out var units)
                && units > 0
                ? units
                : null;
        }

        /// <summary>
        /// "Price = £103.06/HR" on a LABOUR or PAINT WORK heading row: the
        /// words from "Price" on are read with their spaces removed, so the
        /// figure reads whether it prints as one word or several, with or
        /// without a thousands comma. Anything else is no rate.
        /// </summary>
        private static decimal? ReadRatePerHour(VisualRow row)
        {
            const string label = "Price=";
            const string perHour = "/HR";
            var start = -1;
            for (var index = 0; index < row.Words.Count; index++)
            {
                if (row.Words[index].Text.StartsWith("Price", StringComparison.Ordinal))
                {
                    start = index;
                    break;
                }
            }
            if (start < 0)
            {
                return null;
            }

            var joined = string.Concat(row.Words.Skip(start).Select(word => word.Text));
            var end = joined.IndexOf(perHour, StringComparison.Ordinal);
            if (!joined.StartsWith(label, StringComparison.Ordinal) || end < label.Length)
            {
                return null;
            }
            var figure = joined[label.Length..end].TrimStart('£').Replace(",", "", StringComparison.Ordinal);
            return decimal.TryParse(figure, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var rate)
                && rate > 0m
                ? rate
                : null;
        }

        /// <summary>
        /// A section that produced lines must carry the document's own total
        /// for those lines, and the parsed values must reproduce it exactly.
        /// A section that prints a total above zero and produced no lines
        /// lost them all, which no sum can show, so it rejects the import too.
        /// </summary>
        private void VerifySection(Section section, string name)
        {
            var state = sections[section];
            if (state.Lines.Count == 0)
            {
                if (state.PrintedTotal is { } printed && printed != 0m)
                {
                    throw new EstimateParseRejectedException(
                        $"The {name} lines do not add up to the document's own printed total, so nothing was imported.");
                }
                return;
            }
            if (state.PrintedTotal is null)
            {
                throw new EstimateParseRejectedException(
                    $"The document's own total for its {name} lines could not be found, so nothing was imported.");
            }
            var sum = state.Values.Sum();
            if (sum != state.PrintedTotal.Value)
            {
                throw new EstimateParseRejectedException(
                    $"The {name} lines do not add up to the document's own printed total, so nothing was imported.");
            }
        }

        private void CaptureIdentity(VisualRow row)
        {
            if (invoiceForm && IsClaimReferenceRow(row))
            {
                CaptureClaimIdentity(row);
                return;
            }
            if (documentVersion is null && IsVersionRow(row))
            {
                documentVersion = row.Words[1].Text;
            }
            if (assessmentNumber is not null)
            {
                return;
            }

            // "Assessment Number:" carries its value as the next word along.
            for (var index = 1; index < row.Words.Count - 1; index++)
            {
                var next = row.Words[index + 1];
                if (row.Words[index].Text == "Number:"
                    && row.Words[index - 1].Text == "Assessment"
                    && next.X < 400)
                {
                    assessmentNumber = next.Text;
                    return;
                }
            }
        }

        /// <summary>
        /// "Claim Reference: &lt;reference&gt; ... Created: &lt;date&gt;". The
        /// reference is the next word along, left of the Created column; an
        /// empty reference leaves "Created:" there, which is no reference.
        /// </summary>
        private void CaptureClaimIdentity(VisualRow row)
        {
            if (claimReference is null
                && row.Words.Count > 2
                && row.Words[2].X < 400
                && row.Words[2].Text != "Created:")
            {
                claimReference = row.Words[2].Text;
            }
            for (var index = 1; created is null && index < row.Words.Count - 1; index++)
            {
                if (row.Words[index].Text == "Created:")
                {
                    created = row.Words[index + 1].Text;
                }
            }
        }

        private bool TrySwitchSection(VisualRow row)
        {
            if (row.Words[0].X >= 40)
            {
                return false;
            }

            var text = row.JoinedText;
            var target = text switch
            {
                _ when text.StartsWith("LABOUR", StringComparison.Ordinal) => Section.Labour,
                _ when text.StartsWith("PAINT WORK", StringComparison.Ordinal) => Section.Paint,
                _ when text.StartsWith("PARTS", StringComparison.Ordinal) => Section.Parts,
                _ when text.StartsWith("Extras", StringComparison.Ordinal)
                    || text.StartsWith("EXTRAS", StringComparison.Ordinal) => Section.Extras,
                _ when text.StartsWith("MATERIAL COST", StringComparison.Ordinal) => Section.Materials,
                _ when text.StartsWith("Calculation", StringComparison.Ordinal) => Section.Calculation,
                _ when text.StartsWith("Cost Summary", StringComparison.Ordinal)
                    || text.StartsWith("Assessment Notes", StringComparison.Ordinal)
                    || text.StartsWith("Addresses", StringComparison.Ordinal)
                    || text.StartsWith("Summary Information", StringComparison.Ordinal)
                    || text.StartsWith("Vehicle ", StringComparison.Ordinal) => Section.Ignored,
                _ => Section.None,
            };
            if (target == Section.None)
            {
                return false;
            }

            var previousState = sections.GetValueOrDefault(current);
            ResolveBare(previousState);
            FlushPending(previousState);
            FlushCalculationLabel();
            current = target;
            if (target is Section.Labour or Section.Paint && ReadTimeBasis(row) is { } unitsPerHour)
            {
                sections[target].UnitsPerHour = unitsPerHour;
            }
            if (target is Section.Labour or Section.Paint && ReadRatePerHour(row) is { } ratePerHour)
            {
                sections[target].RatePerHour = ratePerHour;
            }
            return true;
        }

        /// <summary>
        /// The "Total Work Units" / "Sub Total" / "Total Extras" row closes
        /// its section's line collection and carries the printed checksum.
        /// </summary>
        private bool TryCloseWithTotal(VisualRow row, SectionState state)
        {
            var text = row.JoinedText;
            var closes = current switch
            {
                Section.Labour or Section.Paint => text.StartsWith("Total Work Units", StringComparison.Ordinal),
                Section.Parts => text.StartsWith("Sub Total", StringComparison.Ordinal),
                Section.Extras => text.StartsWith("Total Extras", StringComparison.Ordinal),
                _ => false,
            };
            if (!closes)
            {
                return false;
            }

            ResolveBare(state);
            FlushPending(state);
            var lastWord = row.Words[^1].Text;
            state.PrintedTotal = ParseAmount(lastWord)
                ?? throw new EstimateParseRejectedException(
                    "A printed section total could not be read as an amount, so nothing was imported.");
            state.Closed = true;
            return true;
        }

        /// <summary>
        /// The section's column-heading row anchors where each column starts;
        /// heading rows never carry lines. The invoice form's PAINT WORK
        /// heading prints the paint type where "Description" stands, so a
        /// paint heading with "Work Units" and no "Description" takes the
        /// description column from LABOUR's.
        /// </summary>
        private bool TryCaptureColumnAnchors(VisualRow row, SectionState state)
        {
            var description = row.Words.FirstOrDefault(word => word.Text == "Description");
            if (description is not null)
            {
                state.DescriptionX = description.X;
                var part = row.Words.FirstOrDefault(word => word.Text == "Part");
                state.PartNumberX = part?.X;
                var betterment = row.Words.FirstOrDefault(
                    word => word.Text is "Bet." or "Betterment");
                state.BettermentX = betterment?.X;
                var price = row.Words.LastOrDefault(word => word.Text == "Price");
                if (price is not null)
                {
                    state.ValueZoneX = price.X - 40;
                }
                var work = row.Words.FirstOrDefault(word => word.Text == "Work");
                if (work is not null)
                {
                    state.ValueZoneX ??= work.X - 30;
                }
                return true;
            }

            for (var index = 0; index < row.Words.Count - 1; index++)
            {
                if (row.Words[index].Text == "Work" && row.Words[index + 1].Text == "Units")
                {
                    state.ValueZoneX ??= row.Words[index].X - 30;
                    if (current == Section.Paint)
                    {
                        state.DescriptionX ??= sections[Section.Labour].DescriptionX;
                    }
                    return true;
                }
            }

            return row.JoinedText.StartsWith("Price Valid", StringComparison.Ordinal);
        }

        /// <summary>
        /// A row whose only content is one number in the value zone is the
        /// value printed one baseline below its description row. It must pair
        /// with the immediately preceding line, still valueless, within the
        /// pairing tolerance — anything else is ambiguous and rejects the
        /// import rather than risking money on the wrong line.
        /// </summary>
        private bool TryAttachValueRow(VisualRow row, SectionState state)
        {
            var words = row.Words.Where(word => word.Text != "*").ToArray();
            if (words.Length != 1 || state.ValueZoneX is not { } valueZoneX || words[0].X < valueZoneX)
            {
                return false;
            }

            var amount = ParseLineValue(words[0].Text)
                ?? throw new EstimateParseRejectedException(
                    "An amount in the estimate could not be read, so nothing was imported.");
            if (bare is not null)
            {
                if (bare.Y - row.Y > ValuePairingTolerance)
                {
                    throw new EstimateParseRejectedException(
                        "An amount in the estimate could not be matched to its line, so nothing was imported.");
                }
                FlushPending(state);
                bare.Value = amount;
                pending = bare;
                bare = null;
                return true;
            }
            if (pending is null || pending.Value is not null || pending.Y - row.Y > ValuePairingTolerance)
            {
                throw new EstimateParseRejectedException(
                    "An amount in the estimate could not be matched to its line, so nothing was imported.");
            }

            pending.Value = amount;
            return true;
        }

        private void ReadLineRow(VisualRow row, SectionState state)
        {
            var descriptionX = state.DescriptionX!.Value;
            var partX = state.PartNumberX;
            var bettermentX = state.BettermentX;
            var valueZoneX = state.ValueZoneX;

            var guide = new List<string>();
            var description = new List<string>();
            var partNumber = new List<string>();
            var betterment = new List<string>();
            decimal? inlineValue = null;
            foreach (var word in row.Words)
            {
                if (word.Text == "*" || (current == Section.Extras && word.Text == "Specialist"))
                {
                    continue;
                }
                if (valueZoneX is { } valueX && word.X >= valueX)
                {
                    inlineValue = ParseLineValue(word.Text)
                        ?? throw new EstimateParseRejectedException(
                            "An amount in the estimate could not be read, so nothing was imported.");
                    continue;
                }
                if (bettermentX is { } betX && word.X >= betX - 8)
                {
                    betterment.Add(word.Text);
                    continue;
                }
                if (partX is { } partNumberX && word.X >= partNumberX - 8)
                {
                    partNumber.Add(word.Text);
                    continue;
                }
                if (word.X >= descriptionX - 8)
                {
                    description.Add(word.Text);
                    continue;
                }
                guide.Add(word.Text);
            }

            if (description.Count == 0)
            {
                // A label or spacer row (e.g. "Repair / Guide", "Number") carries no line.
                return;
            }

            var line = new PendingLine
            {
                Y = row.Y,
                GuideCode = guide.Count == 0 ? null : string.Join(' ', guide),
                Description = string.Join(' ', description),
                PartNumber = partNumber.Count == 0 ? null : string.Join(' ', partNumber),
                Betterment = betterment.Count == 0 ? null : string.Join(' ', betterment),
                Value = inlineValue,
            };
            ResolveBare(state);
            if (line is { GuideCode: null, PartNumber: null, Betterment: null, Value: null })
            {
                bare = line;
                return;
            }

            FlushPending(state);
            pending = line;
        }

        /// <summary>
        /// The held description-only row received no value row, so it was
        /// continuation text under the previous line; it never carries money.
        /// </summary>
        private void ResolveBare(SectionState? state)
        {
            if (bare is null)
            {
                return;
            }
            if (state is null)
            {
                bare = null;
                return;
            }
            if (pending is not null)
            {
                pending.Description = $"{pending.Description} {bare.Description}";
            }
            else if (state.Lines.Count > 0)
            {
                var previous = state.Lines[^1];
                state.Lines[^1] = previous with
                {
                    Description = $"{previous.Description} {bare.Description}",
                };
            }
            else
            {
                throw new EstimateParseRejectedException(
                    "Text in the estimate could not be attributed to a line, so nothing was imported.");
            }
            bare = null;
        }

        /// <summary>Emits the line still waiting for a value row, valueless.</summary>
        private void FlushPending(SectionState? state)
        {
            if (pending is null || state is null)
            {
                pending = null;
                return;
            }

            // The row's identity in the document is its section and its
            // ordinal within that section, so it survives the concatenation
            // of the four sections into one ordered line set.
            state.Lines.Add(ToLine(pending) with
            {
                SourceRowIdentity = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{current.ToString().ToLowerInvariant()}:{state.Lines.Count + 1}"),
            });
            if (pending.Value is { } value)
            {
                state.Values.Add(value);
            }
            pending = null;
        }

        private EstimateLineInput ToLine(PendingLine line)
        {
            var description = line.Description;
            if (current is Section.Labour or Section.Paint)
            {
                RequireTimeBasis(current);
            }
            return current switch
            {
                Section.Labour => new(
                    LabourType(description), line.GuideCode, description,
                    WorkUnits: InHours(current, line.Value), Price: null, Unpriced: false,
                    PartNumber: null, Betterment: null,
                    EvidenceLabel: "case", Justification: null),
                Section.Paint => new(
                    PaintType(description), line.GuideCode, description,
                    WorkUnits: null, Price: null, Unpriced: false,
                    PartNumber: null, Betterment: null,
                    EvidenceLabel: "case", Justification: null,
                    PaintWorkUnits: InHours(current, line.Value)),
                Section.Parts => new(
                    "new_part", line.GuideCode, description,
                    WorkUnits: null, Price: line.Value, Unpriced: line.Value is null,
                    PartNumber: line.PartNumber, Betterment: line.Betterment,
                    EvidenceLabel: "case", Justification: null),
                Section.Extras => new(
                    "specialist_fixed", line.GuideCode, description,
                    WorkUnits: null, Price: line.Value, Unpriced: line.Value is null,
                    PartNumber: null, Betterment: line.Betterment,
                    EvidenceLabel: "case", Justification: null),
                _ => throw new EstimateParseRejectedException(
                    "Text in the estimate could not be attributed to a line, so nothing was imported."),
            };
        }

        private static string LabourType(string description) => description switch
        {
            _ when description.StartsWith("Specialist", StringComparison.OrdinalIgnoreCase) => "specialist_wu",
            _ when description.StartsWith("REPAIR", StringComparison.OrdinalIgnoreCase) => "repair",
            _ when description.StartsWith("CHECK", StringComparison.OrdinalIgnoreCase) => "check_labour",
            _ => "rnr",
        };

        private static string PaintType(string description) => description switch
        {
            _ when description.Contains("NEW PART PAINT", StringComparison.OrdinalIgnoreCase) => "paint_new",
            _ when description.Contains("BLEND", StringComparison.OrdinalIgnoreCase) => "paint_blend",
            _ when description.Contains("PREPARATION", StringComparison.OrdinalIgnoreCase) => "paint_prep",
            _ => "paint_repair",
        };

        /// <summary>
        /// A line's printed value, which may carry its "*" mark joined to it
        /// ("3.0*") rather than as a separate word; the mark is dropped
        /// either way.
        /// </summary>
        private static decimal? ParseLineValue(string text) =>
            ParseAmount(text.Length > 1 && text.EndsWith('*') ? text[..^1] : text);
    }
}
