using Pegasus.Core.Assessment;

namespace Pegasus.Core.Tests.Assessment;

public sealed class OriginalReportFieldsTests
{
    /// <summary>The values the box only shows: each is the report's own printing.</summary>
    [Fact]
    public void OnlyTheDurationTheGuideAndTheAdjustmentsAreNotEdited()
    {
        Assert.Equal(
            [
                "original_report.guide",
                "original_report.repair_days_maximum",
                "original_report.repair_days_minimum",
                "original_report.valuation_adjustment"
            ],
            OriginalReportFields.Definitions.Values
                .Where(field => !field.IsEditable)
                .Select(field => field.Path)
                .Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// The figures are the report's, not the Case's assessment, so no
    /// assessment save can write one.
    /// </summary>
    [Fact]
    public void OnlyTheFourDetailsAreAssessmentFields()
    {
        Assert.Equal(
            [
                "original_report.assessor",
                "original_report.outcome",
                "original_report.report_date",
                "original_report.roadworthiness"
            ],
            OriginalReportFields.Definitions.Keys
                .Where(AssessmentVocabulary.Definitions.ContainsKey)
                .Order(StringComparer.Ordinal));
        Assert.All(
            OriginalReportFields.Definitions.Keys,
            path => Assert.True(AssessmentVocabulary.IsOriginalReportPath(path)));
    }

    [Theory]
    [InlineData("14.5", "14.5")]
    [InlineData("14.50", "14.5")]
    [InlineData("35", "35")]
    [InlineData("0", "0")]
    [InlineData(" ", null)]
    public void LabourHoursKeepTheirDecimals(string typed, string? stored) =>
        Assert.Equal(stored, AssessmentPolicy.NormalizeValue(
            OriginalReportFields.Definitions[OriginalReportFields.LabourHours].Definition, typed));

    [Theory]
    [InlineData("-1")]
    [InlineData("1.234")]
    [InlineData("1,5")]
    [InlineData("half a day")]
    public void LabourHoursThatAreNotANumberAreRefused(string typed) =>
        Assert.Throws<ArgumentException>(() => AssessmentPolicy.NormalizeValue(
            OriginalReportFields.Definitions[OriginalReportFields.LabourHours].Definition, typed));
}
