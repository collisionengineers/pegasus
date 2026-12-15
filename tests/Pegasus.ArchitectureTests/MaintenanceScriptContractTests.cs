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
        Assert.Equal(
            "Pegasus is being updated. This page will return automatically when it is ready.",
            OperatorLabels.Shell.DownForMaintenanceSignedInMessage);
        Assert.Equal(
            "Pegasus is being updated. Refresh this page shortly to sign in.",
            OperatorLabels.Shell.DownForMaintenanceSignedOutMessage);
        Assert.Contains(
            "data-maintenance-heading=\"@OperatorLabels.Shell.DownForMaintenance\"",
            layout,
            StringComparison.Ordinal);
        Assert.Contains(
            "data-maintenance-message=\"@OperatorLabels.Shell.DownForMaintenanceSignedInMessage\"",
            layout,
            StringComparison.Ordinal);
        Assert.Contains(
            "root.getAttribute('data-maintenance-heading')",
            site,
            StringComparison.Ordinal);
        Assert.Contains(
            "root.getAttribute('data-maintenance-message')",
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
        Assert.DoesNotContain(
            "'" + OperatorLabels.Shell.DownForMaintenanceSignedInMessage + "'",
            site,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "\"" + OperatorLabels.Shell.DownForMaintenanceSignedInMessage + "\"",
            site,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "'" + OperatorLabels.Shell.DownForMaintenanceSignedOutMessage + "'",
            site,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "\"" + OperatorLabels.Shell.DownForMaintenanceSignedOutMessage + "\"",
            site,
            StringComparison.Ordinal);
    }

    [Fact]
    public void SiteJsConfirmsAtZeroSilencesOtherRequestsKeepsPollingThrough403AndNavigatesOn204()
    {
        var site = Read("src", "Pegasus.Web", "wwwroot", "js", "site.js");

        // Zero-confirmation protects open tabs if a countdown was cancelled in its last minute.
        Assert.Contains("if (seconds <= 0) { confirmAtZero(); return; }", site, StringComparison.Ordinal);
        Assert.Contains("if (response.status === 204) {", site, StringComparison.Ordinal);

        // Once maintenance starts, only the status poll via rawFetch may run; every other
        // script's fetch / XHR / beacon is silenced so stopped/starting sites are not hammered.
        Assert.Contains("var rawFetch = window.fetch.bind(window);", site, StringComparison.Ordinal);
        Assert.Contains("function silenceOtherRequests()", site, StringComparison.Ordinal);
        Assert.Contains("window.fetch = function () { return new Promise(", site, StringComparison.Ordinal);
        Assert.Contains("window.XMLHttpRequest.prototype.send = function ()", site, StringComparison.Ordinal);
        Assert.Contains("navigator.sendBeacon = function ()", site, StringComparison.Ordinal);

        // Existing navless frame reuse and GET-only return navigation (no POST replay via reload()).
        Assert.Contains("shell.className = 'external-shell external-shell--maintenance';", site, StringComparison.Ordinal);
        Assert.Contains("identity.className = 'auth-identity';", site, StringComparison.Ordinal);
        Assert.Contains("main.className = 'auth-panel';", site, StringComparison.Ordinal);
        Assert.Contains("card.className = 'auth-card auth-card--maintenance';", site, StringComparison.Ordinal);
        Assert.Contains("card.setAttribute('role', 'status');", site, StringComparison.Ordinal);
        Assert.Contains("card.setAttribute('aria-live', 'polite');", site, StringComparison.Ordinal);
        Assert.Contains("emblem.className = 'maintenance-emblem';", site, StringComparison.Ordinal);
        Assert.Contains("emblem.setAttribute('aria-hidden', 'true');", site, StringComparison.Ordinal);
        Assert.Contains("icon.setAttribute('class', 'maintenance-icon');", site, StringComparison.Ordinal);
        Assert.Contains("wrenchPath.setAttribute('d', '" + MaintenanceGate.WrenchIconPath + "');", site, StringComparison.Ordinal);
        Assert.Contains("body.className = 'maintenance-message';", site, StringComparison.Ordinal);
        Assert.Contains("bar.className = 'maintenance-bar';", site, StringComparison.Ordinal);
        Assert.Contains("bar.setAttribute('aria-hidden', 'true');", site, StringComparison.Ordinal);
        Assert.Contains("document.body.classList.remove('has-viewer', 'has-expanded');", site, StringComparison.Ordinal);
        Assert.Contains("document.body.replaceChildren.apply(document.body, kept);", site, StringComparison.Ordinal);
        Assert.Contains("root.getAttribute('data-maintenance-return')", site, StringComparison.Ordinal);
        var safeReturnStart = site.IndexOf("function safeReturnUrl(", StringComparison.Ordinal);
        var returnStart = site.IndexOf("function returnToPage()", StringComparison.Ordinal);
        var returnEnd = site.IndexOf("function enterMaintenance()", returnStart, StringComparison.Ordinal);
        Assert.True(safeReturnStart >= 0 && returnStart > safeReturnStart && returnEnd > returnStart, "site.js lacks safeReturnUrl() / returnToPage().");
        var returnBody = site[safeReturnStart..returnEnd];
        Assert.Contains("raw.indexOf('#')", returnBody, StringComparison.Ordinal);
        Assert.Contains("raw.charAt(0) !== '/'", returnBody, StringComparison.Ordinal);
        Assert.Contains("raw.charAt(1) === '/' || raw.charAt(1) === '\\\\'", returnBody, StringComparison.Ordinal);
        Assert.DoesNotContain("window.location.hash", returnBody, StringComparison.Ordinal);
        Assert.DoesNotContain("stopped = true", returnBody, StringComparison.Ordinal);
        Assert.DoesNotContain("clearInterval(interval)", returnBody, StringComparison.Ordinal);
        Assert.Contains("var returnRetryMs = 60000;", site, StringComparison.Ordinal);
        Assert.Contains("if (returnStartedAt !== null && now - returnStartedAt < returnRetryMs) { return; }", returnBody, StringComparison.Ordinal);
        Assert.True(
            returnBody.IndexOf("returnStartedAt = now;", StringComparison.Ordinal) < returnBody.IndexOf("window.location.replace(target);", StringComparison.Ordinal),
            "returnToPage() must record the return before it navigates, so a later 204 cannot cancel a page that is still loading.");
        Assert.Contains("window.location.replace(target);", returnBody, StringComparison.Ordinal);
        Assert.DoesNotContain("window.location.reload()", returnBody, StringComparison.Ordinal);

        // Hidden tab waking past known deadline swaps on 403/5xx/network failure.
        Assert.Contains("pastKnownDeadline = !!(id && (performance.now() >= deadline || Date.now() >= wallDeadline));", site, StringComparison.Ordinal);

        // During maintenance, Azure's stopped-site 403 must keep polling, not stop.
        var pollStart = site.IndexOf("function poll()", StringComparison.Ordinal);
        Assert.True(pollStart >= 0, "site.js lacks poll().");
        var maintenanceBranchStart = site.IndexOf("if (inMaintenance) {", pollStart, StringComparison.Ordinal);
        Assert.True(maintenanceBranchStart > pollStart, "site.js lacks the inMaintenance poll branch.");
        var maintenanceBranchEnd = site.IndexOf("if (pastKnownDeadline &&", maintenanceBranchStart, StringComparison.Ordinal);
        Assert.True(maintenanceBranchEnd > maintenanceBranchStart, "site.js lacks the pastKnownDeadline check after inMaintenance.");
        var maintenanceBranch = site[maintenanceBranchStart..maintenanceBranchEnd];
        Assert.Contains("response.status === 204", maintenanceBranch, StringComparison.Ordinal);
        Assert.Contains("returnToPage();", maintenanceBranch, StringComparison.Ordinal);
        Assert.DoesNotContain("response.status === 403", maintenanceBranch, StringComparison.Ordinal);
    }

    [Fact]
    public void MaintenanceMarkupAndCssStayInParityBetweenHostAndScript()
    {
        var gate = Read("src", "Pegasus.Web", "Maintenance", "MaintenanceGate.cs");
        var site = Read("src", "Pegasus.Web", "wwwroot", "js", "site.js");
        var css = Read("src", "Pegasus.Web", "wwwroot", "css", "site.css");

        Assert.Contains("class=\"external-shell external-shell--maintenance\"", gate, StringComparison.Ordinal);
        Assert.Contains("class=\"auth-card auth-card--maintenance\" role=\"status\" aria-live=\"polite\"", gate, StringComparison.Ordinal);
        Assert.Contains("class=\"maintenance-emblem\" aria-hidden=\"true\"", gate, StringComparison.Ordinal);
        Assert.Contains("class=\"maintenance-icon\"", gate, StringComparison.Ordinal);
        Assert.Contains("<path d=\"{WrenchIconPath}\" />", gate, StringComparison.Ordinal);
        Assert.Contains("<p class=\"maintenance-message\">{message}</p>", gate, StringComparison.Ordinal);
        Assert.Contains("<div class=\"maintenance-bar\" aria-hidden=\"true\"></div>", gate, StringComparison.Ordinal);
        Assert.Contains("OperatorLabels.Shell.DownForMaintenanceSignedInMessage", gate, StringComparison.Ordinal);
        Assert.Contains("OperatorLabels.Shell.DownForMaintenanceSignedOutMessage", gate, StringComparison.Ordinal);
        Assert.DoesNotContain("lucide-sprite.svg", gate, StringComparison.Ordinal);
        Assert.DoesNotContain("<style", gate, StringComparison.OrdinalIgnoreCase);

        Assert.Contains("shell.className = 'external-shell external-shell--maintenance';", site, StringComparison.Ordinal);
        Assert.Contains("card.className = 'auth-card auth-card--maintenance';", site, StringComparison.Ordinal);
        Assert.Contains("emblem.className = 'maintenance-emblem';", site, StringComparison.Ordinal);
        Assert.Contains("icon.setAttribute('class', 'maintenance-icon');", site, StringComparison.Ordinal);
        Assert.Contains("wrenchPath.setAttribute('d', '" + MaintenanceGate.WrenchIconPath + "');", site, StringComparison.Ordinal);
        Assert.Contains("body.className = 'maintenance-message';", site, StringComparison.Ordinal);
        Assert.Contains("bar.className = 'maintenance-bar';", site, StringComparison.Ordinal);

        Assert.Contains(".external-shell--maintenance{", css, StringComparison.Ordinal);
        Assert.Contains(".external-shell--maintenance .auth-identity{", css, StringComparison.Ordinal);
        Assert.Contains(".external-shell--maintenance .auth-panel{", css, StringComparison.Ordinal);
        Assert.Contains(".external-shell--maintenance .auth-card--maintenance{", css, StringComparison.Ordinal);
        Assert.Contains(".maintenance-emblem{", css, StringComparison.Ordinal);
        Assert.Contains(".maintenance-icon{", css, StringComparison.Ordinal);
        Assert.Contains(".external-shell--maintenance .auth-card--maintenance .maintenance-message{", css, StringComparison.Ordinal);
        Assert.Contains(".maintenance-bar{", css, StringComparison.Ordinal);
        Assert.Contains("@keyframes maintenance-glide{", css, StringComparison.Ordinal);
        Assert.Contains(".maintenance-bar::after{animation:none;left:33.333%;transform:none}", css, StringComparison.Ordinal);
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
