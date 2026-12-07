using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Pegasus.Core.Cases;

namespace Pegasus.Web.Pages.Cases;

/// <summary>
/// A primary view is addressed by its Case type's own key: <c>inspection</c> on
/// an Inspection + Audit Case, <c>primary</c> on a standalone Audit Case. A read
/// that names the other type's key opens the Case's default view; a write that
/// names it is not found, so neither work is changed. A request with no view
/// key reads nothing here.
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
        if (named.Length > 0
            && Guid.TryParse(Convert.ToString(context.RouteData.Values["id"], CultureInfo.InvariantCulture), out var caseId)
            && await _getCaseKind.ExecuteAsync(caseId, context.HttpContext.RequestAborted) is { } caseType
            && named.Any(key => key != DetailsModel.PrimaryViewKeyOf(caseType)))
        {
            context.Result = HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)
                ? new LocalRedirectResult(request.PathBase + request.Path + QueryString.Create(request.Query.Where(entry =>
                    !string.Equals(entry.Key, ViewField, StringComparison.OrdinalIgnoreCase))))
                : new NotFoundResult();
            return;
        }

        await next();
    }
}
