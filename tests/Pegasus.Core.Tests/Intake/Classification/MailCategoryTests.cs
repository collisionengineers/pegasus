using Pegasus.Core.Intake;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Tests.Intake.Classification;

public sealed class MailCategoryTests
{
    [Fact]
    public void ExactlyTheFourCategoriesExist()
    {
        string[] expected = ["new-instruction", "triage-request", "cancellation", "pre-pegasus-case"];
        Assert.Equal(expected, MailCategories.All.Select(MailCategories.Code).ToArray());
    }

    /// <summary>
    /// Pre-Pegasus case is a classified
    /// category with no work type, set only by correction.
    /// </summary>
    [Fact]
    public void PrePegasusCaseIsAClassifiedCategoryWithNoCaseType()
    {
        var result = MailClassificationResult.Classified(
            MailCategory.PrePegasusCase, [], "reason", "policy", 1);

        Assert.True(result.IsClassified);
        Assert.True(result.Is(MailCategory.PrePegasusCase));
        Assert.Null(result.CaseType);
        Assert.Equal("pre-pegasus-case", MailCategories.Code(MailCategory.PrePegasusCase));
        Assert.True(MailCategories.TryParse("pre-pegasus-case", out var parsed));
        Assert.Equal(MailCategory.PrePegasusCase, parsed);
    }

    [Fact]
    public void EveryCodeRoundTrips()
    {
        foreach (var category in MailCategories.All)
        {
            var code = MailCategories.Code(category);
            Assert.Equal(category, MailCategories.Parse(code));
            Assert.True(MailCategories.TryParse(code, out var parsed));
            Assert.Equal(category, parsed);
        }
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("post-report-emails")]
    [InlineData("query")]
    [InlineData("case-update")]
    [InlineData("pre-instruction")]
    [InlineData("images-received")]
    [InlineData("billing")]
    [InlineData("general")]
    [InlineData("not-client-related")]
    [InlineData("internal-cc")]
    [InlineData("Query")]
    [InlineData("")]
    [InlineData(null)]
    public void UnknownCodeDoesNotParse(string? code)
    {
        Assert.False(MailCategories.TryParse(code, out _));
    }

    [Fact]
    public void ReplyContextLivesOnTheResult()
    {
        var reply = MailClassificationResult.Classified(
            MailCategory.NewInstruction,
            [],
            "reason",
            "policy",
            1,
            isReplyContext: true);

        Assert.True(reply.IsClassified);
        Assert.True(reply.Is(MailCategory.NewInstruction));
        Assert.True(reply.IsReplyContext);
    }

    [Fact]
    public void UnclassifiedHasNoCategory()
    {
        var result = MailClassificationResult.Unclassified([], "reason", "policy", 1);

        Assert.False(result.IsClassified);
        Assert.Null(result.Category);
        Assert.False(result.Is(MailCategory.Cancellation));
    }

    [Fact]
    public void ResultCarriesNoQueueTriageRoutingOrFolderDestination()
    {
        string[] separatedConcerns = ["queue", "folder", "destination", "triageroute", "outlook"];
        foreach (var property in typeof(MailClassificationResult).GetProperties())
        {
            Assert.DoesNotContain(
                separatedConcerns,
                concern => property.Name.Contains(concern, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Theory]
    [InlineData("opens-no-type", true, null, null)]
    [InlineData("opens-client-no-category", true, CaseQueryCategoryType.ClientQuery, null)]
    [InlineData("opens-client-consistency", true, CaseQueryCategoryType.ClientQuery, CaseQueryCategory.Consistency)]
    [InlineData("opens-misc-with-category", true, CaseQueryCategoryType.Miscellaneous, CaseQueryCategory.Pav)]
    [InlineData("closed-with-type", false, CaseQueryCategoryType.Miscellaneous, null)]
    [InlineData("closed-with-category", false, null, CaseQueryCategory.Pav)]
    [InlineData("closed-with-pair", false, CaseQueryCategoryType.ClientQuery, CaseQueryCategory.Pav)]
    public void ClassificationResultRefusesDisagreeingOpensQueryAndCategory(
        string name,
        bool opensQuery,
        CaseQueryCategoryType? queryCategoryType,
        CaseQueryCategory? queryCategory)
    {
        Assert.NotEmpty(name);

        Assert.Throws<ArgumentException>(() => MailClassificationResult.Unclassified(
            [], "reason", "policy", 1, opensQuery, queryCategoryType, queryCategory));
        Assert.Throws<ArgumentException>(() => MailClassificationResult.Classified(
            MailCategory.NewInstruction,
            [],
            "reason",
            "policy",
            1,
            opensQuery: opensQuery,
            queryCategoryType: queryCategoryType,
            queryCategory: queryCategory));
    }

    [Theory]
    [InlineData("closed-none", false, null, null)]
    [InlineData("opens-client-pav", true, CaseQueryCategoryType.ClientQuery, CaseQueryCategory.Pav)]
    [InlineData("opens-tpi-consistency", true, CaseQueryCategoryType.TpiQuery, CaseQueryCategory.Consistency)]
    [InlineData("opens-misc", true, CaseQueryCategoryType.Miscellaneous, null)]
    public void ClassificationResultAcceptsAgreeingOpensQueryAndCategory(
        string name,
        bool opensQuery,
        CaseQueryCategoryType? queryCategoryType,
        CaseQueryCategory? queryCategory)
    {
        Assert.NotEmpty(name);

        var result = MailClassificationResult.Unclassified(
            [], "reason", "policy", 1, opensQuery, queryCategoryType, queryCategory);

        Assert.Equal(opensQuery, result.OpensQuery);
        Assert.Equal(queryCategoryType, result.QueryCategoryType);
        Assert.Equal(queryCategory, result.QueryCategory);
    }

    [Fact]
    public void RecordConstructorPreservesPreChangeHistoricalSnapshotWithoutQueryCategory()
    {
        var historical = new MailClassificationResult(
            MailClassificationOutcome.Unclassified,
            null,
            [],
            "Matched PAV dispute sentence.",
            "principal_mail_classification",
            4,
            OpensQuery: true);

        Assert.True(historical.OpensQuery);
        Assert.Null(historical.QueryCategoryType);
        Assert.Null(historical.QueryCategory);
    }
}
