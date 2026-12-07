using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Pegasus.Core.Cases;

namespace Pegasus.Web.Pages.Cases;

/// <summary>
/// A primary view is addressed by its Case type's own key: <c>inspection</c> on
/// an Inspection + Audit Case, <c>primary</c> on a standalone Audit Case. A read
/// that names the other type's key opens the Case's default view; a write that
/// names it is not found, so neither work is changed. A handler binds a posted
/// identity ahead of the route's, so a request that names a primary view and a
/// second Case is not found either: the Case checked is the Case acted on. A
/// request with no view key reads nothing here.
/// </summary>
public sealed class CaseViewRouteFilter(IGetCaseKind getCaseKind) : IAsyncPageFilter
{
    private const string ViewField = "view";

    private readonly IGetCaseKind _getCaseKind = getCaseKind ?? throw new ArgumentNullException(nameof(getCaseKind));

    public Task OnPageHandlerSelectionAsync(PageHandlerSelectedContext context) => Task.CompletedTask;

    public async Task OnPageHandlerExecutionAsync(
        PageHandlerExecutingContext context,
        PageHandlerExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        var request = context.HttpContext.Request;
        var named = request.Query[ViewField]
            .Concat(request.HasFormContentType ? request.Form[ViewField] : default)
            .Select(DetailsModel.ViewRouteOf)
            .OfType<string>()
            .ToArray();
        // The Case pages name their route's Case id, or caseId under Documents.
        var identityKey = context.RouteData.Values.ContainsKey("id") ? "id" : "caseId";
        if (named.Length > 0
            && Guid.TryParse(
                Convert.ToString(context.RouteData.Values[identityKey], CultureInfo.InvariantCulture),
                out var caseId))
        {
            var otherCase = request.Query[identityKey]
                .Concat(request.HasFormContentType ? request.Form[identityKey] : default)
                .Any(value => !Guid.TryParse(value, out var bound) || bound != caseId);
            if (otherCase)
            {
                context.Result = new NotFoundResult();
                return;
            }
            if (await _getCaseKind.ExecuteAsync(caseId, context.HttpContext.RequestAborted) is { } caseType
                && named.Any(key => key != DetailsModel.PrimaryViewKeyOf(caseType)))
            {
                context.Result = HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)
                    ? new LocalRedirectResult(request.PathBase + request.Path + QueryString.Create(request.Query.Where(entry =>
                        !string.Equals(entry.Key, ViewField, StringComparison.OrdinalIgnoreCase))))
                    : new NotFoundResult();
                return;
            }
        }

        await next();
    }
}
