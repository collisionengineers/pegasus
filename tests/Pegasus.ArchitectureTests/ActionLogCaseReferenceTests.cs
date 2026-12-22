using System.Text.RegularExpressions;
using Pegasus.Core.Operations;
using Pegasus.Web.Mcp;
using Pegasus.Web.Pages.Administration;

namespace Pegasus.ArchitectureTests;

/// <summary>
/// Action logs names the Case of an Automation call only for the tools its page
/// lists, so a tool that records a Case as its resource and is not listed shows
/// a dash. The list is held here to the tools' own source.
/// </summary>
public sealed partial class ActionLogCaseReferenceTests
{
    private const string CaseResourceText = "AutomationMcpAuditor.Resource(caseId)";

    [Fact]
    public void EveryToolThatRecordsACaseIsNamedWithItsCaseReference()
    {
        var tools = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(
            Path.Combine(RepositoryRoot.Find(), "src", "Pegasus.Web", "Mcp"), "*.cs"))
        {
            var source = File.ReadAllText(file);
            var records = CaseResource().Matches(source);
            // A call written in a shape this test cannot read fails it.
            Assert.Equal(source.Split(CaseResourceText).Length - 1, records.Count);
            foreach (Match record in records)
            {
                var tool = record.Groups["tool"].Value;
                if (tool != "tool")
                {
                    tools.Add(tool.Trim('"'));
                    continue;
                }

                // One helper records for every mutation that names itself to it.
                var named = Mutation().Matches(source);
                Assert.NotEmpty(named);
                tools.UnionWith(named.Select(match => match.Groups["tool"].Value));
            }
        }

        Assert.NotEmpty(tools);
        Assert.All(tools, tool => Assert.True(
            LogsModel.IsCaseReference(new ActionLogRow(
                Guid.Empty, AutomationMcpAuditor.AutomationAggregateType, tool, Guid.Empty.ToString(),
                "actor", DateTimeOffset.UnixEpoch, "Succeeded", "correlation", null)),
            tool));
    }

    [GeneratedRegex("""(?<tool>"pegasus_[a-z_]+"|tool),\s*AutomationMcpAuditor\.Resource\(caseId\)""")]
    private static partial Regex CaseResource();

    [GeneratedRegex("""MutateAsync\(\s*"(?<tool>pegasus_[a-z_]+)""")]
    private static partial Regex Mutation();
}
