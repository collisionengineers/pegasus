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
        if (IsAllowedDuringMaintenance(context.Request.Path, isMachineSurface))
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

    internal static string BuildSafeGetReturnUrl(HttpRequest request)
    {
        var path = request.PathBase.Add(request.Path).ToUriComponent();
        if (string.IsNullOrEmpty(path))
        {
            path = "/";
        }

        if (!request.QueryString.HasValue)
        {
            return path;
        }

        var parsed = QueryHelpers.ParseQuery(request.QueryString.Value);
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

        return kept.Count == 0 ? path : QueryHelpers.AddQueryString(path, kept);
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
        var encodedCss = WebUtility.HtmlEncode(cssUrl);
        var encodedMark = WebUtility.HtmlEncode(markUrl);
        var htmlAttributes = new StringBuilder("lang=\"en\"");
        if (authenticated)
        {
            htmlAttributes.Append(" data-maintenance-active=\"\"");
            if (!string.IsNullOrEmpty(returnUrl))
            {
                htmlAttributes.Append(" data-maintenance-return=\"");
                htmlAttributes.Append(WebUtility.HtmlEncode(returnUrl));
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
            {banner}    <div class="external-shell">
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
                        <section class="auth-card" role="status" aria-live="polite">
                            <h1>{heading}</h1>
                        </section>
                    </main>
                </div>
            {scriptTag}</body>
            </html>
            """;
    }
}
