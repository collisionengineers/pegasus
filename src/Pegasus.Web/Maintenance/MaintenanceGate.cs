using System.Net;
using System.Text;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.WebUtilities;
using Pegasus.Web.PhotoCapture;
using Pegasus.Web.Presentation;

namespace Pegasus.Web.Maintenance;

/// <summary>
/// Serves the Down for maintenance page on staff browser routes while
/// <see cref="ShutdownScheduleReader"/> reports <see cref="ShutdownPhase.Maintenance"/>.
/// </summary>
/// <remarks>
/// Runs after <c>UseAuthorization()</c> so anonymous requests to protected
/// routes (<c>/Cases</c>, <c>/</c>) keep returning their normal <c>302</c>
/// redirect to <c>/Account/SignIn</c> (verified by
/// <c>scripts/Invoke-ProductionSmoke.ps1</c> and App Service Always On);
/// browsers following that redirect land on <c>/Account/SignIn</c> and receive
/// the maintenance page. Machine surfaces, public customer photo capture,
/// static assets (already short-circuited), the Graph webhook and the
/// maintenance status poll pass through untouched.
/// </remarks>
internal static class MaintenanceGate
{
    /// <summary>
    /// Inline Lucide <c>wrench</c> path shared with <c>site.js</c>
    /// <c>enterMaintenance()</c> so the host-served screen never depends on
    /// <c>lucide-sprite.svg</c> while the app is being replaced.
    /// </summary>
    internal const string WrenchIconPath =
        "M14.7 6.3a1 1 0 0 0 0 1.4l1.6 1.6a1 1 0 0 0 1.4 0l3.106-3.105c.32-.322.863-.22.983.218a6 6 0 0 1-8.259 7.057l-7.91 7.91a1 1 0 0 1-2.999-3l7.91-7.91a6 6 0 0 1 7.057-8.259c.438.12.54.662.219.984z";

    public static bool IsAllowedDuringMaintenance(
        PathString path,
        Func<PathString, bool> isMachineSurface) =>
        isMachineSurface(path)
        || PhotoCaptureSurface.IsPublicPath(path)
        || path.Equals(ShutdownStatus.Path, StringComparison.OrdinalIgnoreCase)
        || path.Equals(GraphMailWebhook.Path, StringComparison.OrdinalIgnoreCase);

    public static async Task InvokeAsync(
        HttpContext context,
        RequestDelegate next,
        ShutdownScheduleReader reader,
        IWebHostEnvironment environment,
        IConfiguration configuration,
        IFileVersionProvider fileVersions,
        Func<PathString, bool> isMachineSurface)
    {
        // Re-executed error or status-code replays (/status/{code}, /Error)
        // belong to an original request that already passed this gate (for
        // example, a 401 on /maintenance/shutdown-status or a fault on the
        // Graph webhook or /capture/api); never rewrite them into 200 HTML.
        if (context.Features.Get<IStatusCodeReExecuteFeature>() is not null
            || context.Features.Get<IExceptionHandlerFeature>() is not null
            || IsAllowedDuringMaintenance(context.Request.Path, isMachineSurface))
        {
            await next(context);
            return;
        }

        var snapshot = await reader.ReadAsync(context.RequestAborted);
        if (snapshot.Phase != ShutdownPhase.Maintenance)
        {
            await next(context);
            return;
        }

        if (context.Features.Get<IStatusCodePagesFeature>() is { } statusCodePages)
        {
            statusCodePages.Enabled = false;
        }

        // Answer 200 rather than 503: infra/modules/platform.bicep defines the
        // Sev1 alert web-http5xx on more than one HTTP 5xx response in five
        // minutes, so a 503 maintenance page would fire it on every release.
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.Headers.CacheControl = "no-store";
        context.Response.ContentType = "text/html; charset=utf-8";

        if (HttpMethods.IsHead(context.Request.Method))
        {
            return;
        }

        var authenticated = context.User.Identity?.IsAuthenticated == true;
        var cssUrl = ResolveAssetUrl(context, fileVersions, "css/site.css");
        var markUrl = ResolveAssetUrl(context, fileVersions, "images/pegasus-mark-refined-256.png");
        var scriptUrl = authenticated ? ResolveAssetUrl(context, fileVersions, "js/site.js") : null;
        var showTestBanner = ShellRail.ShowTestEnvironmentBanner(environment, configuration);
        var returnUrl = authenticated && !HttpMethods.IsGet(context.Request.Method)
            ? BuildSafeGetReturnUrl(context.Request)
            : null;

        var html = BuildHtml(
            cssUrl,
            markUrl,
            scriptUrl,
            showTestBanner,
            authenticated,
            returnUrl);

        await context.Response.WriteAsync(html, Encoding.UTF8, context.RequestAborted);
    }

    private static readonly string[] PostOnlyCaseSubPaths =
    [
        "/Tasks",
        "/Workflow",
        "/Custody",
        "/Closure",
        "/Vehicle",
        "/Documents/Export"
    ];

    internal static bool IsSafeLocalReturnUrl(string? candidate) =>
        !string.IsNullOrEmpty(candidate)
        && candidate[0] == '/'
        && (candidate.Length == 1 || (candidate[1] != '/' && candidate[1] != '\\'))
        && !candidate.Contains('#', StringComparison.Ordinal)
        && !candidate.Contains('\r', StringComparison.Ordinal)
        && !candidate.Contains('\n', StringComparison.Ordinal);

    internal static string SanitizeLocalReturnUrl(string? candidate)
    {
        if (string.IsNullOrEmpty(candidate))
        {
            return "/";
        }

        // Strip any #fragment so a client-side location.replace() is always a
        // full cross-document GET navigation, never a same-document fragment scroll.
        var hashIndex = candidate.IndexOf('#', StringComparison.Ordinal);
        var withoutFragment = hashIndex >= 0 ? candidate[..hashIndex] : candidate;
        return IsSafeLocalReturnUrl(withoutFragment) ? withoutFragment : "/";
    }

    internal static string BuildSafeGetReturnUrl(HttpRequest request)
    {
        if (TrySameOriginRefererPathAndQuery(request, out var refererTarget))
        {
            return SanitizeLocalReturnUrl(refererTarget);
        }

        return SanitizeLocalReturnUrl(NormalizeSafeGetPathAndQuery(
            request.PathBase.Add(request.Path).ToUriComponent(),
            request.QueryString.HasValue ? request.QueryString.Value : null));
    }

    private static bool TrySameOriginRefererPathAndQuery(HttpRequest request, out string target)
    {
        target = string.Empty;
        var referer = request.Headers.Referer.ToString();
        if (string.IsNullOrWhiteSpace(referer)
            || !Uri.TryCreate(referer, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, request.Scheme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.Host, request.Host.Host, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var requestPort = request.Host.Port ?? (string.Equals(request.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ? 443 : 80);
        if (uri.Port != requestPort)
        {
            return false;
        }

        if (!IsSafeLocalReturnUrl(uri.AbsolutePath))
        {
            return false;
        }

        var normalized = NormalizeSafeGetPathAndQuery(uri.AbsolutePath, uri.Query);
        if (string.IsNullOrEmpty(normalized))
        {
            return false;
        }

        target = normalized;
        return true;
    }

    private static string NormalizeSafeGetPathAndQuery(string? rawPath, string? rawQuery)
    {
        if (!IsSafeLocalReturnUrl(rawPath))
        {
            return "/";
        }

        var path = rawPath!;
        if (path.Equals("/Account/SignOut", StringComparison.OrdinalIgnoreCase))
        {
            return "/";
        }

        if (TryFallbackFromPostOnlyCaseSubPath(path, out var casePath))
        {
            return SanitizeLocalReturnUrl(casePath);
        }

        if (string.IsNullOrEmpty(rawQuery))
        {
            return path;
        }

        var parsed = QueryHelpers.ParseQuery(rawQuery);
        var kept = new List<KeyValuePair<string, string?>>();
        foreach (var entry in parsed)
        {
            if (string.Equals(entry.Key, "handler", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var value in entry.Value)
            {
                kept.Add(new KeyValuePair<string, string?>(entry.Key, value));
            }
        }

        return SanitizeLocalReturnUrl(kept.Count == 0 ? path : QueryHelpers.AddQueryString(path, kept));
    }

    private static bool TryFallbackFromPostOnlyCaseSubPath(string path, out string casePath)
    {
        casePath = string.Empty;
        foreach (var suffix in PostOnlyCaseSubPaths)
        {
            if (path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                var prefix = path[..^suffix.Length];
                if (prefix.StartsWith("/Cases/", StringComparison.OrdinalIgnoreCase)
                    && prefix.Length > "/Cases/".Length)
                {
                    casePath = prefix;
                    return true;
                }
            }
        }

        return false;
    }

    private static string ResolveAssetUrl(
        HttpContext context,
        IFileVersionProvider fileVersions,
        string assetPath)
    {
        var pathBase = context.Request.PathBase;
        var asset = context.GetEndpoint()?.Metadata.GetMetadata<ResourceAssetCollection>()?[assetPath]
            ?? assetPath;
        return fileVersions.AddFileVersionToPath(pathBase, pathBase + "/" + asset);
    }

    private static string BuildHtml(
        string cssUrl,
        string markUrl,
        string? scriptUrl,
        bool showTestBanner,
        bool authenticated,
        string? returnUrl)
    {
        var heading = WebUtility.HtmlEncode(OperatorLabels.Shell.DownForMaintenance);
        var message = WebUtility.HtmlEncode(authenticated
            ? OperatorLabels.Shell.DownForMaintenanceSignedInMessage
            : OperatorLabels.Shell.DownForMaintenanceSignedOutMessage);
        var encodedCss = WebUtility.HtmlEncode(cssUrl);
        var encodedMark = WebUtility.HtmlEncode(markUrl);
        var htmlAttributes = new StringBuilder("lang=\"en\"");
        if (authenticated)
        {
            htmlAttributes.Append(" data-maintenance-active=\"\"");
            if (!string.IsNullOrEmpty(returnUrl))
            {
                htmlAttributes.Append(" data-maintenance-return=\"");
                htmlAttributes.Append(WebUtility.HtmlEncode(SanitizeLocalReturnUrl(returnUrl)));
                htmlAttributes.Append('"');
            }
        }

        var banner = showTestBanner
            ? $"    <div class=\"env-banner\" data-test-environment-banner>{WebUtility.HtmlEncode(OperatorLabels.Shell.TestEnvironment)}</div>\n"
            : string.Empty;
        var scriptTag = scriptUrl is not null
            ? $"    <script src=\"{WebUtility.HtmlEncode(scriptUrl)}\"></script>\n"
            : string.Empty;

        return $"""
            <!DOCTYPE html>
            <html {htmlAttributes}>
            <head>
                <meta charset="utf-8" />
                <meta name="viewport" content="width=device-width, initial-scale=1.0" />
                <title>{heading} · Pegasus</title>
                <link rel="stylesheet" href="{encodedCss}" />
            </head>
            <body>
            {banner}    <div class="external-shell external-shell--maintenance">
                    <aside class="auth-identity">
                        <div class="auth-brand">
                            <img src="{encodedMark}" alt="" width="96" height="96" />
                            <div class="brand-copy">
                                <strong>PEGASUS</strong>
                                <span>Case management</span>
                            </div>
                        </div>
                        <p class="auth-company">Collision Engineers</p>
                    </aside>
                    <main id="main-content" class="auth-panel" tabindex="-1">
                        <section class="auth-card auth-card--maintenance" role="status" aria-live="polite">
                            <div class="maintenance-emblem" aria-hidden="true">
                                <svg class="maintenance-icon" width="48" height="48" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true" focusable="false"><path d="{WrenchIconPath}" /></svg>
                            </div>
                            <h1>{heading}</h1>
                            <p class="maintenance-message">{message}</p>
                            <div class="maintenance-bar" aria-hidden="true"></div>
                        </section>
                    </main>
                </div>
            {scriptTag}</body>
            </html>
            """;
    }
}
