using System.Security.Cryptography;
using Pegasus.Core.Assessment;
using Pegasus.Core.Documents;
using Pegasus.Infrastructure.Assessment;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Provider recognition on <see cref="PdfEstimateDocumentParser"/> across
/// direct imports, Glass's session calculation sheets and the Worker's
/// filed-estimate sweep. Built in-test with PdfPig's writer and synthetic
/// values; carries no <c>Corpus</c> trait so CI runs it in the ordinary shards.
/// </summary>
public sealed class PdfEstimateDocumentParserTests
{
    private static readonly string[] ExpectedLineTypes =
        ["new_part", "specialist_wu", "paint_new", "specialist_wu"];

    [Theory]
    [InlineData("Glass's Information Services")]
    [InlineData("Glass`s Information Services")]
    public async Task AGlassCalculationSheetIsRecognisedAndParsedWithAnApostropheOrABacktick(
        string providerHeading)
    {
        var pdf = CalculationSheetPdf(providerHeading);
        var parser = new PdfEstimateDocumentParser();

        var parsed = parser.Parse(pdf);
        Assert.Equal(RepairSpecificationSourceRoute.Glasses, parsed.Route);
        Assert.Equal("Glass's", parsed.ProviderName);
        Assert.Equal("10.10.2026 2026.10.", parsed.SourceVersion);
        Assert.Equal(80.00m, parsed.LabourRate);
        Assert.Equal(ExpectedLineTypes, parsed.Lines.Select(line => line.Type));
        Assert.Equal("PN-BUMPER-1", parsed.Lines[0].PartNumber);
        Assert.Equal(560.00m, parsed.SourceTotals!.Net);
        Assert.Equal(112.00m, parsed.SourceTotals.Vat);
        Assert.Equal(672.00m, parsed.SourceTotals.Gross);

        var sheet = PdfEstimateDocumentParser.ReadGlassSheet(pdf);
        Assert.Equal("123456001", sheet.Identity.TypeNumber);
        Assert.Equal(560.00m, sheet.Estimate.SourceTotals!.Net);

        var candidate = new EstimateRecognitionCandidate(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            "1_Estimate-V1.pdf",
            "application/pdf",
            pdf.Length,
            Convert.ToHexStringLower(SHA256.HashData(pdf)),
            IsGenerated: false);
        var store = new SingleDocumentStore(candidate, pdf);
        var sweep = new RecogniseFiledEstimates(store, store, [parser]);

        var sweepResult = await sweep.ExecuteAsync(maximumItems: 10);

        Assert.Equal(new RecogniseFiledEstimatesResult(1, 1, 0, 0, null), sweepResult);
        Assert.Equal((true, "Glass's"), store.Recorded[candidate.VersionId]);
    }

    [Theory]
    [InlineData("Glass's Information Services")]
    [InlineData("Glass`s Information Services")]
    public void CompetingProvidersAreRefusedWithAnApostropheOrABacktick(
        string providerHeading)
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);
        page.AddText(providerHeading, 9, new PdfPoint(28, 700), font);
        page.AddText("Audatex System", 9, new PdfPoint(28, 680), font);

        var refusal = Assert.Throws<EstimateParseRejectedException>(
            () => new PdfEstimateDocumentParser().Parse(builder.Build()));

        Assert.Contains("exactly one supported estimate provider", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnrecognisedGlassHeadingIsRefusedAsNoSupportedProvider()
    {
        var pdf = CalculationSheetPdf("Glasses Information Services");

        var refusal = Assert.Throws<EstimateParseRejectedException>(
            () => new PdfEstimateDocumentParser().Parse(pdf));

        Assert.Contains("exactly one supported estimate provider", refusal.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// QDOS26225-p's real sheets (4 December 2026): <c>Kit</c> ends at
    /// 203.068 on the baseline and <c>KET</c> starts at 205.000, where the
    /// <c>Part no.</c> heading starts. The sheet's font reports the font's
    /// whole box for every glyph (<c>t</c> runs to 213.229, <c>K</c> starts
    /// at 199.960), so measured on the boxes the two letters overlap and no
    /// gap is found; the gap is the baseline's.
    /// </summary>
    [Fact]
    public void TheColumnGapIsMeasuredOnTheBaselineNotOnTheLetterBoxes()
    {
        Assert.True(PdfEstimateDocumentParser.IsColumnGap(previousEnd: 203.068, currentStart: 205.000, columnX: 205.000));
        // The same two letters by their boxes: no gap, which is why the boxes are not used.
        Assert.False(PdfEstimateDocumentParser.IsColumnGap(previousEnd: 213.229, currentStart: 199.960, columnX: 205.000));
        // A letter that follows on with no gap is the same word, whatever column it reaches.
        Assert.False(PdfEstimateDocumentParser.IsColumnGap(previousEnd: 205.000, currentStart: 205.000, columnX: 205.000));
        // A gap of under a point is letter spacing, not a column.
        Assert.False(PdfEstimateDocumentParser.IsColumnGap(previousEnd: 204.300, currentStart: 205.000, columnX: 205.000));
        // A gap that ends short of the column is two words of the description.
        Assert.False(PdfEstimateDocumentParser.IsColumnGap(previousEnd: 190.000, currentStart: 193.000, columnX: 205.000));
    }

    [Fact]
    public void NonGlassPdfKeepsPdfPigWordBoundaryAndMatchesAudatexReader()
    {
        var pdf = AudatexWithGapWordPdf();

        var parsed = new PdfEstimateDocumentParser().Parse(pdf);
        var (rows, glass) = PdfEstimateDocumentParser.ExtractRows(pdf);
        var devEquivalent = AudatexEstimatePdfParser.Parse(rows);
        var partCodeWords = Assert.Single(rows, row =>
            row.Words.Any(word => word.Text == "Part") && row.Words.Any(word => word.Text == "Code"));

        Assert.False(glass);
        Assert.Equal(RepairSpecificationSourceRoute.AudatexPdf, parsed.Route);
        Assert.Equal("Part Code", string.Join(' ', partCodeWords.Words
            .Where(word => word.Text is "Part" or "Code")
            .Select(word => word.Text)));
        Assert.Equal("Part Code", parsed.Lines[0].Description);
        Assert.Equal(
            devEquivalent.Lines.Select(line => (line.Type, line.Description, line.WorkUnits, line.Price)),
            parsed.Lines.Select(line => (line.Type, line.Description, line.WorkUnits, line.Price)));
    }

    [Fact]
    public void GlassProviderLineCrossingThePartsColumnRemainsRecognised()
    {
        var pdf = CalculationSheetPdf(customHeading: page =>
        {
            var font = page.AddStandard14Font(Standard14Font.Helvetica);
            // Information is one PdfPig word at x=181, crossing the parts-number column at x=205.
            return (y, targetPage) =>
            {
                targetPage.AddText("Glass's", 9, new PdfPoint(148, y), font);
                targetPage.AddText("Information", 9, new PdfPoint(181, y), font);
                targetPage.AddText("Services", 9, new PdfPoint(231, y), font);
            };
        });

        var (rows, glass) = PdfEstimateDocumentParser.ExtractRows(pdf);
        var parsed = new PdfEstimateDocumentParser().Parse(pdf);
        var heading = Assert.Single(rows, row => row.JoinedText == "Glass's Information Services");

        Assert.True(glass);
        Assert.Contains(heading.Words, word => word.Text == "Information");
        Assert.Equal(RepairSpecificationSourceRoute.Glasses, parsed.Route);
        Assert.Equal("Glass's", parsed.ProviderName);
    }

    private static byte[] AudatexWithGapWordPdf()
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);
        void Text(double x, double y, string text) => page.AddText(text, 9, new PdfPoint(x, y), font);

        Text(20, 700, "Assessment Number:");
        Text(167, 700, "TEST01");
        Text(20, 688, "Version:");
        Text(80, 688, "V1/1");

        Text(20, 660, "LABOUR");
        Text(291, 660, "Time Basis 10 WU = 1 HR. Price = £80.00/HR");
        Text(20, 648, "Number");
        Text(159, 648, "Description");
        Text(485, 648, "Work");
        Text(518, 648, "Units");
        Text(20, 636, "12 34 567");
        // Helvetica 9 pt "Part" at x=182.5 ends at x=199.01, leaving a 1.19 pt gap before "Code" at x=200.2.
        Text(182.5, 636, "Part");
        Text(200.2, 636, "Code");
        Text(522, 635, "9.0");
        Text(259, 600, "Total");
        Text(291, 600, "Work");
        Text(324, 600, "Units");
        Text(515, 600, "9.0");

        Text(20, 580, "PAINT WORK");
        Text(291, 580, "Time Basis 10 WU = 1 HR. Price = £80.00/HR");
        Text(20, 568, "Number");
        Text(159, 568, "Description");
        Text(485, 568, "Work");
        Text(518, 568, "Units");
        Text(20, 556, "283");
        Text(159, 556, "FRONT BUMPER NEW PART PAINT");
        Text(522, 555, "16.2");
        Text(259, 544, "Total");
        Text(291, 544, "Work");
        Text(324, 544, "Units");
        Text(515, 544, "16.2");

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
        Text(242, 496, "51 11");
        Text(353, 496, "0%");
        Text(501, 495, "£100.00");
        Text(214, 472, "Sub");
        Text(239, 472, "Total");
        Text(490, 472, "£100.00");

        Text(20, 22, "Audatex System Using Manufacturer Times");
        return builder.Build();
    }

    private static byte[] CalculationSheetPdf(
        string providerHeading = "Glass's Information Services",
        Func<PdfDocumentBuilder, Action<double, PdfPageBuilder>>? customHeading = null)
    {
        var builder = new PdfDocumentBuilder();
        var drawHeading = customHeading?.Invoke(builder);
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);
        var y = 800d;
        void Put(params (double X, string Text)[] words)
        {
            y -= 11;
            foreach (var (x, text) in words)
            {
                if (text.Length > 0)
                {
                    page.AddText(text, 5, new PdfPoint(x, y), font);
                }
            }
        }

        if (drawHeading is not null)
        {
            y -= 11;
            drawHeading(y, page);
        }
        else
        {
            Put((28, providerHeading));
        }
        Put((28, "Calculation"));
        Put((28, "Client:"));
        Put((28, "Make / Model / Type:"), (200, "Example / Saloon / 1.6 Petrol [01.2026]"));
        Put((28, "Glass's national Code"), (200, "123456001"));
        Put((28, "Vehicle Registration Number:"));
        Put((28, "VIN:"));
        Put((28, "Date:"), (200, "10.10.2026"));
        Put((28, "Labour time unit:"), (200, "1 Hour"));
        Put((28, "Currency:"), (200, "GBP"));
        Put((28, "Database version:"), (200, "2026.10."));

        Put((28, "Body"), (237, "Repair"), (359, "Overlap-time"));
        Put((239, "type"), (311, "time"), (462, "costs"), (521, "costs"));
        Put((28, "1001"), (92, "Rear Bumper Cover"), (247, "RP"), (318, "1.00"), (467, "80.00"), (526, "200.00"));
        Put((28, "Labour costs"), (465, "80.00"));
        Put((28, "Material costs"), (530, "200.00"));
        Put((28, "Total Body"), (510, "280.00"));

        Put((28, "Auxiliary work"), (237, "Repair"), (359, "Overlap-time"));
        Put((239, "type"), (311, "time"), (462, "costs"), (521, "costs"));
        Put((28, "NN"), (92, "Pre & Post Diagnostics"), (247, "EC"), (318, "0.50"), (467, "40.00"), (526, "0.00"), (557, "F"));
        Put((28, "Labour costs"), (465, "40.00"));
        Put((28, "Material costs"), (530, "0.00"));
        Put((28, "Total Auxiliary work"), (510, "40.00"));

        Put((28, "Paint"), (233, "Paint type"), (304, "Paint level"), (512, "Material"));
        Put((302, "level"), (375, "time"), (521, "costs"));
        Put((28, "Rear Bumper, Complete"), (253, "200"), (312, "K1R"), (383, "1.00"), (457, "80.00"), (527, "120.00"));
        Put((28, "Labour costs"), (448, "80.00"));
        Put((28, "Material costs"), (518, "120.00"));
        Put((28, "Total Paint"), (510, "200.00"));

        Put((28, "Additional costs"), (237, "Repair"), (359, "Overlap-time"));
        Put((239, "type"), (311, "time"), (462, "costs"), (521, "costs"));
        Put((28, "Set-up time"), (247, "EC"), (318, "0.50"), (467, "40.00"), (532, "0.00"));
        Put((28, "Labour costs"), (465, "40.00"));
        Put((28, "Material costs"), (530, "0.00"));
        Put((28, "Total Additional costs"), (526, "40.00"));

        Put((28, "Summary"), (230, "Labour rate"));
        Put((28, "Body"), (249, "80.00"), (395, "1.00"), (454, "80.00"), (515, "200.00"));
        Put((28, "Auxiliary work"), (249, "80.00"), (395, "0.50"), (454, "40.00"), (515, "0.00"));
        Put((28, "Paint"), (249, "80.00"), (395, "1.00"), (454, "80.00"), (515, "120.00"));
        Put((28, "Additional costs"), (459, "40.00"), (535, "0.00"));
        Put((28, "Total Labour"), (387, "2.50"), (441, "240.00"));
        Put((28, "Total Material"), (511, "320.00"));
        Put((28, "Repair costs excl. VAT"), (511, "560.00"));
        Put((28, "VAT"), (49, "(20.00"), (82, "%)"), (515, "112.00"));
        Put((28, "Repair costs incl. VAT"), (505.5, "672.00"));

        Put((28, "Part name"), (205, "Part no."), (334, "Previous part no."), (478, "Material costs"));
        Put((28, "Rear Bumper Cover"), (205, "PN-BUMPER-1"), (528, "200.00"));
        Put((28, "Total Parts"), (509.5, "200.00"));
        Put((28, "Attention: Listed part numbers are for information only and CANNOT be used for ordering purposes."));

        Put((28, "Part name"), (205, "Position no."));
        Put((28, "Rear Bumper Cover"), (205, "1001"));
        Put((28, "Pre & Post Diagnostics"));
        Put((28, "Abbreviations"), (205, "Description"));
        return builder.Build();
    }

    private sealed class SingleDocumentStore(EstimateRecognitionCandidate storedCandidate, byte[] content)
        : IEstimateRecognitionCandidates, IReadLogicalDocumentVersion
    {
        public Dictionary<Guid, (bool IsEstimate, string? Provider)> Recorded { get; } = [];

        public Task<IReadOnlyList<EstimateRecognitionCandidate>> ListAsync(
            int maximumItems,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<EstimateRecognitionCandidate>>([storedCandidate]);

        public Task RecordAsync(
            Guid versionId, bool isEstimate, string? provider, CancellationToken cancellationToken)
        {
            Recorded.Add(versionId, (isEstimate, provider));
            return Task.CompletedTask;
        }

        public Task RecordProviderAsync(Guid versionId, string provider, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public void Defer(Guid versionId)
        {
        }

        public Task RecordReadingAsync(
            EstimateRecognitionCandidate candidate,
            FiledEstimateReading reading,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<LogicalDocumentContent> OpenAsync(
            ReadLogicalDocumentVersionRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new LogicalDocumentContent(
                new MemoryStream(content),
                request.DocumentId,
                request.VersionId,
                null,
                request.ExpectedSha256,
                content.Length,
                storedCandidate.FileName,
                storedCandidate.MediaType));
    }
}
