using System.Text.Json;
using System.Text.Json.Serialization;
using Pegasus.Core.ImageIntake;

namespace Pegasus.Core.Tests.ImageIntake;

public sealed class DashboardMileageParserTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    [Theory]
    [InlineData("label")]
    [InlineData("adjacent-trip")]
    [InlineData("decimal")]
    [InlineData("unit-typo")]
    [InlineData("colon")]
    [InlineData("year")]
    [InlineData("plate-number")]
    [InlineData("separate-trip")]
    public void ReadsRecordedLinesOrDeclines(string key)
    {
        using var stream = typeof(DashboardMileageParserTests).Assembly.GetManifestResourceStream(
            "Pegasus.Core.Tests.ImageIntake.Fixtures.dashboard-lines.json");
        Assert.NotNull(stream);
        var cases = JsonSerializer.Deserialize<Fixture[]>(stream, JsonOptions);
        Assert.NotNull(cases);
        var example = Assert.Single(cases, item => item.Key == key);
        var result = new DashboardMileageParser().Parse(example.Lines);
        if (example.Figure is null)
        {
            Assert.Null(result.Read);
            Assert.Equal(DashboardDeclineReason.NoCandidate, result.DeclineReason);
            return;
        }

        Assert.NotNull(result.Read);
        Assert.Equal(example.Figure, result.Read.Figure);
        Assert.Equal(example.Unit, result.Read.Unit);
        Assert.Contains(result.Read.Line, example.Lines);
    }

    [Fact]
    public void ConflictingReadingsDeclineUntilTheBandLeavesOne()
    {
        DashboardTextLine[] lines =
        [
            new("50000 mi", 0.99, new(1, 1, 100, 20)),
            new("70000 mi", 0.99, new(1, 100, 100, 120))
        ];
        var parser = new DashboardMileageParser();
        Assert.Equal(DashboardDeclineReason.Ambiguous, parser.Parse(lines).DeclineReason);
        Assert.Equal(DashboardDeclineReason.NoBand, parser.Parse(lines, requireBand: true).DeclineReason);
        var checkedResult = parser.Parse(lines, new(49000, 51000), requireBand: true);
        Assert.Equal(50000, checkedResult.Read?.Figure);
    }

    private sealed record Fixture(string Key, DashboardTextLine[] Lines, int? Figure, DashboardMileageUnit? Unit);
}
