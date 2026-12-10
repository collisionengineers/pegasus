using System.Numerics;
using Pegasus.Core.Intake;
using Pegasus.Infrastructure.Intake;

namespace Pegasus.Core.Tests.Intake;

public sealed class KnownGraphicsTests
{
    [Fact]
    public void EveryEntryMatchesACopyAtItsReferenceAndAtItsLimit()
    {
        foreach (var entry in KnownGraphics.Entries)
        {
            var width = entry.WidthPixels ?? 1042;
            var height = entry.HeightPixels ?? 580;

            Assert.True(entry.Matches(Image(entry.Fingerprint, width, height)), entry.Name);
            Assert.True(entry.Matches(Image(FlipBits(entry.Fingerprint, entry.MaximumDistance), width, height)), entry.Name);
            Assert.False(entry.Matches(Image(FlipBits(entry.Fingerprint, entry.MaximumDistance + 1), width, height)), entry.Name);
            Assert.False(InstructionEvidenceImages.IsRetentionCandidate(Image(entry.Fingerprint, width, height)), entry.Name);
        }
    }

    [Fact]
    public void ASizedEntryNeverMatchesAnImageOfAnotherSize()
    {
        // The pie chart's fingerprint on a photograph-sized image of another
        // size is a photograph, not the chart.
        var pieChart = Assert.Single(KnownGraphics.Entries, entry => entry.Name == "Bodyshop pie chart");

        Assert.False(pieChart.Matches(Image(pieChart.Fingerprint, 301, 300)));
        Assert.True(InstructionEvidenceImages.IsRetentionCandidate(Image(pieChart.Fingerprint, 301, 300)));
    }

    [Fact]
    public void TheCollisionEngineersLogoMatchesAtAnySize()
    {
        var logo = Assert.Single(KnownGraphics.Entries, entry => entry.Name == "Collision Engineers logo");

        Assert.Null(logo.WidthPixels);
        Assert.True(logo.Matches(Image(logo.Fingerprint, 3150, 1756)));
        Assert.True(logo.Matches(Image(logo.Fingerprint, 563, 318)));
    }

    /// <summary>
    /// The Repair Costs Analysis chart from page 5 of a.QDOS26123's
    /// "Bodyshopreport316478-V1.pdf", as the PDF reader takes it out:
    /// a 300x300 PNG with the soft mask as alpha. It passes the size rule, so
    /// only the bar chart entry keeps it out of the photographs.
    /// </summary>
    [Fact]
    public void TheBodyshopReportBarChartIsNotAPhotograph()
    {
        const string resource = "Pegasus.Core.Tests.Intake.Fixtures.bodyshop-report-316478-bar-chart.png";
        using var stream = typeof(KnownGraphicsTests).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"{resource} is not embedded.");
        using var content = new MemoryStream();
        stream.CopyTo(content);
        var chart = Assert.Single(ImageMeasurement.Complete(
            [Image(null, null, null) with { MediaType = "image/png", Content = content.ToArray() }]));

        Assert.Equal(300, chart.WidthPixels);
        Assert.Equal(300, chart.HeightPixels);
        Assert.Equal("Bodyshop bar chart", Assert.Single(KnownGraphics.Entries, entry => entry.Matches(chart)).Name);
        Assert.False(InstructionEvidenceImages.IsRetentionCandidate(chart));
    }

    /// <summary>
    /// The right-bar-taller copy from "1_Bodyshopreport-V1.pdf" sits 19 from
    /// the first bar chart entry, outside its 16, and only its own entry
    /// matches it.
    /// </summary>
    [Fact]
    public void TheRightBarTallerChartIsOnlyItsOwnEntry()
    {
        var copy = Image(0x0c0e0e0e0ee6e6e6UL, 300, 300);

        Assert.Equal("Bodyshop bar chart, right bar taller", Assert.Single(KnownGraphics.Entries, entry => entry.Matches(copy)).Name);
        Assert.False(InstructionEvidenceImages.IsRetentionCandidate(copy));
    }

    /// <summary>
    /// United Legal Assistance's Bodyshop Pricing Guide pages are photograph
    /// sized, attached and inline alike, so only their entries keep them out
    /// of a Case's images; the same picture at another size is not the guide.
    /// </summary>
    [Fact]
    public void TheUlaBodyshopPricingGuidePagesAreNotPhotographs()
    {
        var pages = KnownGraphics.Entries
            .Where(entry => entry.Name.StartsWith("ULA Bodyshop Pricing Guide", StringComparison.Ordinal))
            .ToArray();

        Assert.Equal(4, pages.Length);
        Assert.All(pages, page =>
        {
            var inline = page.Name.EndsWith("inline", StringComparison.Ordinal);
            var copy = Image(page.Fingerprint, page.WidthPixels, page.HeightPixels) with
            {
                Kind = inline ? IntakeAssetKind.InlineImage : IntakeAssetKind.Attachment,
                Disposition = inline ? IntakeAssetDisposition.Inline : IntakeAssetDisposition.Attachment
            };

            Assert.Equal(page.Name, Assert.Single(KnownGraphics.Entries, entry => entry.Matches(copy)).Name);
            Assert.False(InstructionEvidenceImages.IsRetentionCandidate(copy), page.Name);
            Assert.True(
                InstructionEvidenceImages.IsRetentionCandidate(copy with { WidthPixels = page.WidthPixels + 1 }),
                page.Name);
        });
    }

    /// <summary>
    /// The seven production copies of the Engineering IQ damage diagram, one
    /// per receipt, as the reader fingerprints them: the numbered marker moves,
    /// so the copies differ by up to four bits.
    /// </summary>
    private static readonly ulong[] EngineeringIqDiagramCopies =
    [
        0xcd966262627296ccUL,
        0xcd966262627296ccUL,
        0xed966262627296ccUL,
        0xfd9e6262627296ccUL,
        0xcd966262627296ecUL,
        0xcd9662626272968cUL,
        0xcd966262627296ccUL
    ];

    /// <summary>
    /// PCH's Engineering IQ PDFs embed the provider's logo and a damage
    /// diagram as photograph-sized PNGs, so only their entries keep them out
    /// of a Case's images; the same picture at another size is not either
    /// graphic.
    /// </summary>
    [Fact]
    public void TheEngineeringIqLogoAndDamageDiagramAreNotPhotographs()
    {
        var logo = Assert.Single(KnownGraphics.Entries, entry => entry.Name == "Engineering IQ logo");
        var diagram = Assert.Single(KnownGraphics.Entries, entry => entry.Name == "Engineering IQ damage diagram");
        var copies = EngineeringIqDiagramCopies
            .Select(fingerprint => (Entry: diagram, Copy: EmbeddedPng(fingerprint, 611, 303)))
            .Append((Entry: logo, Copy: EmbeddedPng(0x7068cccc6870966dUL, 453, 363)));

        Assert.All(copies, pair =>
        {
            var name = $"{pair.Entry.Name} 0x{pair.Copy.Fingerprint:x16}";
            Assert.Equal(pair.Entry.Name, Assert.Single(KnownGraphics.Entries, entry => entry.Matches(pair.Copy)).Name);
            Assert.False(InstructionEvidenceImages.IsRetentionCandidate(pair.Copy), name);
            Assert.True(
                InstructionEvidenceImages.IsRetentionCandidate(pair.Copy with { WidthPixels = pair.Copy.WidthPixels + 1 }),
                name);
        });
    }

    /// <summary>
    /// Neither Engineering IQ entry reaches another entry's reference at its
    /// own size, and no other entry reaches theirs.
    /// </summary>
    [Fact]
    public void TheEngineeringIqEntriesMatchNoOtherEntrysReference()
    {
        var engineeringIq = KnownGraphics.Entries
            .Where(entry => entry.Name.StartsWith("Engineering IQ", StringComparison.Ordinal))
            .ToArray();

        Assert.Equal(2, engineeringIq.Length);
        Assert.All(engineeringIq, ours =>
        {
            var width = ours.WidthPixels!.Value;
            var height = ours.HeightPixels!.Value;
            var reference = EmbeddedPng(ours.Fingerprint, width, height);
            Assert.All(KnownGraphics.Entries.Where(other => other.Name != ours.Name), other =>
            {
                Assert.False(
                    ours.Matches(EmbeddedPng(other.Fingerprint, width, height)),
                    $"{ours.Name} matches {other.Name}");
                Assert.False(other.Matches(reference), $"{other.Name} matches {ours.Name}");
            });
        });
    }

    [Fact]
    public void AnImageWithoutAFingerprintMatchesNothing()
    {
        Assert.DoesNotContain(KnownGraphics.Entries, entry => entry.Matches(Image(null, 1042, 580)));
    }

    /// <summary>
    /// The entries are distinct graphics: two sized entries of one size sit
    /// farther apart than their limits added together, and the one entry that
    /// matches any size is not within reach of a sized entry's reference, so
    /// an image is never two graphics at once.
    /// </summary>
    [Fact]
    public void TheEntriesAreDistinct()
    {
        var sized = KnownGraphics.Entries.Where(entry => entry.WidthPixels is not null).ToArray();
        foreach (var size in sized.GroupBy(entry => (entry.WidthPixels, entry.HeightPixels)))
        {
            var entries = size.ToArray();
            for (var first = 0; first < entries.Length; first++)
            {
                for (var second = first + 1; second < entries.Length; second++)
                {
                    Assert.True(
                        BitOperations.PopCount(entries[first].Fingerprint ^ entries[second].Fingerprint)
                            > entries[first].MaximumDistance + entries[second].MaximumDistance,
                        $"{entries[first].Name} and {entries[second].Name} can match one image.");
                }
            }
        }

        Assert.Equal(KnownGraphics.Entries.Count, KnownGraphics.Entries.Select(entry => entry.Name).Distinct().Count());
        foreach (var any in KnownGraphics.Entries.Where(entry => entry.WidthPixels is null))
        {
            Assert.All(sized, entry => Assert.False(
                any.Matches(Image(entry.Fingerprint, entry.WidthPixels!.Value, entry.HeightPixels!.Value)),
                entry.Name));
        }
    }

    private static ulong FlipBits(ulong fingerprint, int count) =>
        fingerprint ^ (count >= 64 ? ulong.MaxValue : (1UL << count) - 1);

    private static IntakeAssetCandidate EmbeddedPng(ulong fingerprint, int width, int height) =>
        Image(fingerprint, width, height) with { FileName = "page-2-image-1.png", MediaType = "image/png" };

    private static IntakeAssetCandidate Image(ulong? fingerprint, int? width, int? height) => new(
        "message, page 1, image 1",
        "page-1-image-1.jpg",
        "image/jpeg",
        new byte[1_000],
        IntakeAssetKind.EmbeddedImage,
        IntakeAssetDisposition.Embedded,
        1,
        WidthPixels: width,
        HeightPixels: height,
        Fingerprint: fingerprint);
}
