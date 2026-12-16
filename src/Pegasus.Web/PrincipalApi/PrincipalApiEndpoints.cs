using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Pegasus.Core;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.PrincipalApi;

namespace Pegasus.Web.PrincipalApi;

internal sealed record PrincipalSubmissionReceiptResponse(
    Guid SubmissionId,
    DateTimeOffset ReceivedAtUtc,
    string? PrincipalReference,
    bool Replayed);

internal sealed record PrincipalSubmissionResultResponse(
    Guid SubmissionId,
    DateTimeOffset ReceivedAtUtc,
    string? PrincipalReference,
    QueuedIntakeStatusKind Status,
    IntakeDecision? Decision,
    IntakeAllocationFailureKind? AllocationFailure,
    string? FailureCode,
    string? CaseReference,
    IReadOnlyList<string> FilesAlreadyHeld);

internal sealed record PrincipalCaseListResponse(
    IReadOnlyList<PrincipalCaseResponse> Items,
    string? NextCursor);

internal sealed record PrincipalCaseResponse(
    string CaseReference,
    string CaseType,
    string? ClaimNumber,
    string? VehicleRegistration,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset LastActivityAtUtc,
    string? Closed,
    IReadOnlyList<PrincipalCaseReportResponse> Reports);

internal sealed record PrincipalCaseReportResponse(
    string Reference,
    string Kind,
    string Outcome,
    DateTimeOffset SentAtUtc,
    PrincipalCaseReportRepairCostsResponse RepairCosts,
    PrincipalCaseReportTotalLossResponse? TotalLoss);

internal sealed record PrincipalCaseReportRepairCostsResponse(
    decimal Labour,
    decimal Paint,
    decimal Parts,
    decimal AdditionalCosts,
    decimal Net,
    decimal Vat,
    decimal Gross);

internal sealed record PrincipalCaseReportTotalLossResponse(
    decimal PreAccidentValue,
    string SalvageCategory,
    decimal SalvageValue,
    decimal Settlement);

/// <summary>
/// Composition for the configuration-gated Principal API. Nothing here is
/// registered unless <c>Features:PrincipalApi</c> enabled it at startup; the
/// application otherwise exposes no such surface and answers 404.
/// </summary>
public static class PrincipalApiEndpoints
{
    public static IServiceCollection AddPegasusPrincipalApi(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, PrincipalApiAuthenticationHandler>(
                PrincipalApi.AuthenticationScheme,
                displayName: "Pegasus Principal API",
                _ => { });
        services.AddAuthorizationBuilder()
            .AddPolicy(PrincipalApi.EndpointPolicy, policy =>
            {
                policy.AddAuthenticationSchemes(PrincipalApi.AuthenticationScheme);
                policy.RequireAuthenticatedUser();
            });
        return services;
    }

    /// <summary>
    /// Maps the bearer-only principal surface. The endpoint policy
    /// authenticates exclusively with the principal scheme, so a staff cookie
    /// never reaches a handler; antiforgery is disabled because there is no
    /// cookie to forge. Every endpoint carries the surface's marker, and each
    /// route answers the methods it does not take with 405.
    /// </summary>
    public static void MapPegasusPrincipalApi(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var v1 = app.MapGroup(PrincipalApi.BasePath)
            .WithMetadata(PrincipalApiSurface.EndpointMarker)
            .RequireAuthorization(PrincipalApi.EndpointPolicy)
            .RequireRateLimiting(PrincipalApi.RateLimitPolicy)
            .DisableAntiforgery();

        var submissions = v1.MapGroup("/submissions");
        submissions.MapPost(string.Empty, SubmitAsync)
            .WithMetadata(new RequestSizeLimitAttribute(
                IntakeEnvelopeLimits.MaximumPrincipalApiRequestLength));
        submissions.MapMethodNotAllowed(string.Empty, HttpMethods.Post);
        submissions.MapGet("/{id:guid}", GetAsync);
        submissions.MapMethodNotAllowed("/{id:guid}", HttpMethods.Get);

        var cases = v1.MapGroup("/cases");
        cases.MapGet(string.Empty, ListCasesAsync);
        cases.MapMethodNotAllowed(string.Empty, HttpMethods.Get);
        cases.MapGet("/{reference}", GetCaseAsync);
        cases.MapMethodNotAllowed("/{reference}", HttpMethods.Get);
    }

    private static async Task<IResult> SubmitAsync(
        HttpContext context,
        ClaimsPrincipal user,
        SubmitPrincipalInstruction submit,
        ISecurityEventWriter securityEvents,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var credential = PrincipalApiAuthenticationHandler.ReadCredential(user);
        var request = context.Request;
        if (!request.HasJsonContentType())
        {
            return Problem(StatusCodes.Status415UnsupportedMediaType, "The submission must be application/json.");
        }
        if (!credential.MaySubmit)
        {
            await securityEvents.AppendAsync(
                new SecurityEvent(
                    Guid.NewGuid(),
                    SecurityEventType.Client,
                    SecurityEventOutcome.Denied,
                    credential.KeyId,
                    timeProvider.GetUtcNow(),
                    context.TraceIdentifier,
                    "principal_credential_paused")
                    // The credential is authenticated here, so the acting
                    // Principal is known even though the subject names the
                    // key that was presented.
                    .By(ActionActor.Principal(credential.PrincipalId)),
                cancellationToken);
            return Problem(StatusCodes.Status403Forbidden, "The principal credential is paused; submissions are refused until it is resumed.");
        }

        string idempotencyKey;
        try
        {
            idempotencyKey = PrincipalSubmissionPolicy.NormalizeIdempotencyKey(
                request.Headers[PrincipalApi.IdempotencyKeyHeader].ToString());
        }
        catch (ArgumentException exception)
        {
            return Problem(StatusCodes.Status400BadRequest, exception.Message);
        }

        // The body is retained exactly as it arrived, so the case's origin is
        // the principal's own instruction rather than a rendering of it. It is
        // read once, bounded, and both parsed and retained from the same bytes.
        var body = await ReadBodyAsync(request, cancellationToken);
        if (body is null)
        {
            return Problem(StatusCodes.Status413PayloadTooLarge, "The submission exceeds the envelope limit.");
        }

        try
        {
            var receipt = await submit.ExecuteAsync(
                new(credential, idempotencyKey, body.Value, context.TraceIdentifier),
                cancellationToken);
            if (!receipt.Replayed)
            {
                context.Response.Headers.Location = $"{PrincipalApi.SubmissionsPath}/{receipt.SubmissionId:D}";
            }

            return Results.Json(
                new PrincipalSubmissionReceiptResponse(
                    receipt.SubmissionId,
                    receipt.ReceivedAtUtc,
                    receipt.PrincipalReference,
                    receipt.Replayed),
                PrincipalInstructionJson.Options,
                statusCode: receipt.Replayed ? StatusCodes.Status200OK : StatusCodes.Status201Created);
        }
        catch (PrincipalInstructionValidationException exception)
        {
            return ValidationProblem(exception.Field, exception.Message);
        }
        catch (PrincipalSubmissionException exception)
        {
            return exception.Error switch
            {
                PrincipalSubmissionError.EnvelopeExceeded =>
                    Problem(StatusCodes.Status413PayloadTooLarge, "The submission exceeds the envelope limit."),
                _ => Problem(StatusCodes.Status409Conflict, "The idempotency key was already used with a different submission.")
            };
        }
        catch (IntakeArtifactRetentionException)
        {
            return Problem(StatusCodes.Status503ServiceUnavailable, "The submission could not be retained; retry with the same idempotency key.");
        }
    }

    /// <summary>
    /// The whole body, or null when it runs past the envelope bound. The bound
    /// is enforced while reading rather than trusted from Content-Length, which
    /// a caller controls and a chunked request omits.
    /// </summary>
    private static async Task<ReadOnlyMemory<byte>?> ReadBodyAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        // A declared length inside the bound only sizes the buffer; the bound itself
        // is still enforced on what is actually read.
        using var buffer = new MemoryStream(
            request.ContentLength is > 0 and <= IntakeEnvelopeLimits.MaximumPrincipalApiRequestLength
                ? (int)request.ContentLength.Value
                : 0);
        var chunk = new byte[81920];
        int read;
        try
        {
            while ((read = await request.Body.ReadAsync(chunk, cancellationToken)) > 0)
            {
                if (buffer.Length + read > IntakeEnvelopeLimits.MaximumPrincipalApiRequestLength)
                {
                    return null;
                }

                await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
            }
        }
        catch (BadHttpRequestException exception)
            when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            // The server's own request size limit is the same bound, and it
            // can stop the read first.
            return null;
        }

        return new ReadOnlyMemory<byte>(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static async Task<IResult> GetAsync(
        Guid id,
        ClaimsPrincipal user,
        GetPrincipalSubmissionResult getResult,
        CancellationToken cancellationToken)
    {
        var result = await getResult.ExecuteAsync(
            PrincipalApiAuthenticationHandler.ReadCredential(user),
            id,
            cancellationToken);
        if (result is null)
        {
            return Problem(StatusCodes.Status404NotFound, "The submission was not found.");
        }

        return Results.Json(
            new PrincipalSubmissionResultResponse(
                result.SubmissionId,
                result.ReceivedAtUtc,
                result.PrincipalReference,
                result.Status,
                result.Decision,
                result.AllocationFailure,
                result.FailureCode,
                result.CaseReference,
                result.FilesAlreadyHeld),
            PrincipalInstructionJson.Options);
    }

    private static async Task<IResult> ListCasesAsync(
        HttpContext context,
        ClaimsPrincipal user,
        ListPrincipalCases listCases,
        CancellationToken cancellationToken)
    {
        var query = context.Request.Query;
        if (!TryReadOptionalQueryParameter(query, "since", out var sinceText))
        {
            return ValidationProblem(
                "since",
                "The since parameter must be an RFC 3339 instant with an offset or a calendar date (YYYY-MM-DD).");
        }

        DateTimeOffset? sinceUtc = null;
        if (sinceText is not null)
        {
            if (!PrincipalCaseReadPolicy.TryParseSince(sinceText, out var parsedSince))
            {
                return ValidationProblem(
                    "since",
                    "The since parameter must be an RFC 3339 instant with an offset or a calendar date (YYYY-MM-DD).");
            }

            sinceUtc = parsedSince;
        }

        if (!TryReadOptionalQueryParameter(query, "limit", out var limitText))
        {
            return ValidationProblem(
                "limit",
                $"The page limit must be between 1 and {CursorPaging.MaximumLimit}.");
        }

        int? limit = null;
        if (limitText is not null)
        {
            if (!int.TryParse(limitText, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsedLimit))
            {
                return ValidationProblem(
                    "limit",
                    $"The page limit must be between 1 and {CursorPaging.MaximumLimit}.");
            }

            limit = parsedLimit;
        }

        if (!TryReadOptionalQueryParameter(query, "cursor", out var cursorText)
            || (cursorText is not null && string.IsNullOrWhiteSpace(cursorText)))
        {
            return ValidationProblem("cursor", "The cursor is invalid or no longer applies to this query.");
        }

        try
        {
            var page = await listCases.ExecuteAsync(
                new ListPrincipalCasesQuery(
                    PrincipalApiAuthenticationHandler.ReadCredential(user),
                    sinceUtc,
                    limit,
                    cursorText),
                cancellationToken);
            return Results.Json(
                new PrincipalCaseListResponse(
                    [.. page.Items.Select(ToCaseResponse)],
                    page.NextCursor),
                PrincipalInstructionJson.Options);
        }
        catch (ArgumentOutOfRangeException exception) when (string.Equals(exception.ParamName, "limit", StringComparison.Ordinal))
        {
            return ValidationProblem("limit", exception.Message);
        }
        catch (CursorRejectedException exception)
        {
            return ValidationProblem("cursor", exception.Message);
        }
    }

    private static async Task<IResult> GetCaseAsync(
        string reference,
        ClaimsPrincipal user,
        GetPrincipalCase getCase,
        CancellationToken cancellationToken)
    {
        var result = await getCase.ExecuteAsync(
            PrincipalApiAuthenticationHandler.ReadCredential(user),
            reference,
            cancellationToken);
        if (result is null)
        {
            return Problem(StatusCodes.Status404NotFound, "The case was not found.");
        }

        return Results.Json(ToCaseResponse(result), PrincipalInstructionJson.Options);
    }

    /// <summary>
    /// Reads an optional single-valued query parameter as raw text, keeping
    /// absent (<c>true</c>, <paramref name="value"/> null) distinct from
    /// present-but-empty or repeated (<c>false</c>).
    /// </summary>
    private static bool TryReadOptionalQueryParameter(IQueryCollection query, string name, out string? value)
    {
        value = null;
        if (!query.TryGetValue(name, out var values))
        {
            return true;
        }

        if (values.Count != 1 || string.IsNullOrEmpty(values[0]))
        {
            return false;
        }

        value = values[0];
        return true;
    }

    private static PrincipalCaseResponse ToCaseResponse(PrincipalCaseRead item) =>
        new(
            item.CaseReference,
            item.CaseType,
            item.ClaimNumber,
            item.VehicleRegistration,
            item.CreatedAtUtc,
            item.LastActivityAtUtc,
            item.Closed,
            [.. item.Reports.Select(ToReportResponse)]);

    private static PrincipalCaseReportResponse ToReportResponse(PrincipalCaseReportRead report) =>
        new(
            report.Reference,
            report.Kind,
            report.Outcome,
            report.SentAtUtc,
            new PrincipalCaseReportRepairCostsResponse(
                report.RepairCosts.Labour,
                report.RepairCosts.Paint,
                report.RepairCosts.Parts,
                report.RepairCosts.AdditionalCosts,
                report.RepairCosts.Net,
                report.RepairCosts.Vat,
                report.RepairCosts.Gross),
            report.TotalLoss is { } totalLoss
                ? new PrincipalCaseReportTotalLossResponse(
                    totalLoss.PreAccidentValue,
                    totalLoss.SalvageCategory,
                    totalLoss.SalvageValue,
                    totalLoss.Settlement)
                : null);

    private static IResult Problem(int statusCode, string title) =>
        Results.Problem(statusCode: statusCode, title: title);

    private static IResult ValidationProblem(string field, string title) =>
        Results.Problem(
            statusCode: StatusCodes.Status400BadRequest,
            title: title,
            extensions: new Dictionary<string, object?> { ["field"] = field });
}
