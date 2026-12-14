using System.Globalization;
using Pegasus.Web.Maintenance;
using Pegasus.Web.Presentation;

namespace Pegasus.ArchitectureTests;

/// <summary>
/// Pins the Down for maintenance contract across _Layout.cshtml, site.js,
/// OperatorLabels.Shell, ShutdownScheduleReader and Invoke-Release.ps1.
/// </summary>
public sealed class MaintenanceScriptContractTests
{
    [Fact]
    public void ShellPublishesMaintenanceHeadingOnceAndSiteJsNeverDuplicatesIt()
    {
        var layout = Read("src", "Pegasus.Web", "Pages", "Shared", "_Layout.cshtml");
        var site = Read("src", "Pegasus.Web", "wwwroot", "js", "site.js");

        Assert.Equal("Down for maintenance", OperatorLabels.Shell.DownForMaintenance);
        Assert.Contains(
            "data-maintenance-heading=\"@OperatorLabels.Shell.DownForMaintenance\"",
            layout,
            StringComparison.Ordinal);
        Assert.Contains(
            "root.getAttribute('data-maintenance-heading')",
            site,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "'" + OperatorLabels.Shell.DownForMaintenance + "'",
            site,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "\"" + OperatorLabels.Shell.DownForMaintenance + "\"",
            site,
            StringComparison.Ordinal);
    }

    [Fact]
    public void SiteJsSwapsAtZeroKeepsPollingThroughStoppedSite403AndReturnsToTargetOn204()
    {
        var site = Read("src", "Pegasus.Web", "wwwroot", "js", "site.js");

        Assert.Contains("if (seconds <= 0) { enterMaintenance(); return; }", site, StringComparison.Ordinal);
        Assert.Contains("shell.className = 'external-shell';", site, StringComparison.Ordinal);
        Assert.Contains("identity.className = 'auth-identity';", site, StringComparison.Ordinal);
        Assert.Contains("main.className = 'auth-panel';", site, StringComparison.Ordinal);
        Assert.Contains("card.className = 'auth-card';", site, StringComparison.Ordinal);
        Assert.Contains("document.body.replaceChildren.apply(document.body, kept);", site, StringComparison.Ordinal);
        Assert.Contains("root.getAttribute('data-maintenance-return')", site, StringComparison.Ordinal);
        Assert.Contains("window.location.replace(target);", site, StringComparison.Ordinal);
        Assert.Contains("window.location.reload();", site, StringComparison.Ordinal);

        // During maintenance, Azure's stopped-site 403 must keep polling, not stop.
        var maintenanceBranchStart = site.IndexOf("if (inMaintenance) {", StringComparison.Ordinal);
        Assert.True(maintenanceBranchStart >= 0, "site.js lacks the inMaintenance poll branch.");
        var maintenanceBranchEnd = site.IndexOf("if (response.status === 401 || response.status === 403", maintenanceBranchStart, StringComparison.Ordinal);
        Assert.True(maintenanceBranchEnd > maintenanceBranchStart, "site.js lacks the non-maintenance auth-stop check.");
        var maintenanceBranch = site[maintenanceBranchStart..maintenanceBranchEnd];
        Assert.Contains("response.status === 204", maintenanceBranch, StringComparison.Ordinal);
        Assert.Contains("returnToPage();", maintenanceBranch, StringComparison.Ordinal);
        Assert.DoesNotContain("response.status === 403", maintenanceBranch, StringComparison.Ordinal);
    }

    [Fact]
    public void ReleaseScriptSafetyCeilingMatchesWebReaderConstant()
    {
        var releaseScript = Read("scripts", "Invoke-Release.ps1");
        Assert.Contains(
            "$maintenanceSafetyCeilingMinutes = " + ShutdownScheduleReader.SafetyCeilingMinutes.ToString(CultureInfo.InvariantCulture),
            releaseScript,
            StringComparison.Ordinal);
    }

    private static string Read(params string[] parts) =>
        File.ReadAllText(Path.Combine([RepositoryRoot.Find(), .. parts]));
}
