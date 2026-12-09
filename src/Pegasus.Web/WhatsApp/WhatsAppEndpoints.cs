using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Pegasus.Core.WhatsApp;
using Pegasus.Web.PrincipalApi;

namespace Pegasus.Web.WhatsApp;

internal sealed record WhatsAppMediaStoredResponse(string StorageKey);

/// <summary>
/// Composition for the readers' surface. Nothing here is registered unless
/// at least one <c>WhatsApp:Readers:&lt;id&gt;:Token</c> is configured; the
/// application otherwise maps no such route and answers 404. The handlers only
/// carry the authenticated reader id and request to a Core use case and its
/// answer back.
/// </summary>
public static class WhatsAppEndpoints
{
    public static IServiceCollection AddPegasusWhatsAppBridge(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, WhatsAppBridgeAuthenticationHandler>(
                WhatsAppApi.AuthenticationScheme,
                displayName: "WhatsApp reader",
                _ => { });
        services.AddAuthorizationBuilder()
            .AddPolicy(WhatsAppApi.EndpointPolicy, policy =>
            {
                policy.AddAuthenticationSchemes(WhatsAppApi.AuthenticationScheme);
                policy.RequireAuthenticatedUser();
            });
        services.AddSingleton(provider =>
            provider.GetRequiredService<WhatsAppBridgeSettings>().OwnNumbers);
        services.AddScoped<IngestWhatsAppBatch>();
        services.AddScoped<RecordWhatsAppHeartbeat>();
        services.AddScoped<StageWhatsAppMedia>();
        return services;
    }

    /// <summary>
    /// Maps the bearer-only surface. The endpoint policy authenticates
    /// exclusively with the reader's scheme, so a staff cookie never reaches a
    /// handler; antiforgery is disabled because there is no cookie to forge.
    /// Every endpoint carries the surface's marker, and each route answers the
    /// methods it does not take with 405.
    /// </summary>
    public static void MapPegasusWhatsAppBridge(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var group = app.MapGroup(WhatsAppApi.SurfacePath)
            .WithMetadata(WhatsAppSurface.EndpointMarker)
            .RequireAuthorization(WhatsAppApi.EndpointPolicy)
            .RequireRateLimiting(WhatsAppApi.RateLimitPolicy)
            .DisableAntiforgery();
        group.MapGet("/state", StateAsync);
        group.MapMethodNotAllowed("/state", HttpMethods.Get);
        group.MapPost("/ingest", IngestAsync)
            .WithMetadata(new RequestSizeLimitAttribute(WhatsAppApi.IngestRequestLimitBytes));
        group.MapMethodNotAllowed("/ingest", HttpMethods.Post);
        group.MapPut("/media/{providerMessageId}", MediaAsync)
            .WithMetadata(new RequestSizeLimitAttribute(StageWhatsAppMedia.MaximumBytes));
        group.MapMethodNotAllowed("/media/{providerMessageId}", HttpMethods.Put);
        group.MapPost("/heartbeat", HeartbeatAsync)
            .WithMetadata(new RequestSizeLimitAttribute(WhatsAppApi.HeartbeatRequestLimitBytes));
        group.MapMethodNotAllowed("/heartbeat", HttpMethods.Post);
    }

    private static async Task<IResult> StateAsync(
        IWhatsAppStore store,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var readerId = WhatsAppReaderIds.Normalize(RequireReaderId(context));
        return Results.Json(await store.GetInstructionsAsync(readerId, cancellationToken));
    }

    private static async Task<IResult> IngestAsync(
        WhatsAppIngestBatch? batch,
        HttpContext context,
        IngestWhatsAppBatch ingest,
        CancellationToken cancellationToken)
    {
        if (batch is null)
        {
            return Problem(StatusCodes.Status400BadRequest, "The batch is missing.");
        }

        try
        {
            return Results.Json(await ingest.ExecuteAsync(RequireReaderId(context), batch, cancellationToken));
        }
        catch (ArgumentException exception)
        {
            return Problem(StatusCodes.Status400BadRequest, exception.Message);
        }
    }

    private static async Task<IResult> HeartbeatAsync(
        WhatsAppHealthInput? health,
        HttpContext context,
        RecordWhatsAppHeartbeat heartbeat,
        CancellationToken cancellationToken)
    {
        try
        {
            return Results.Json(await heartbeat.ExecuteAsync(RequireReaderId(context), health, cancellationToken));
        }
        catch (ArgumentException exception)
        {
            return Problem(StatusCodes.Status400BadRequest, exception.Message);
        }
    }

    private static async Task<IResult> MediaAsync(
        string providerMessageId,
        HttpContext context,
        StageWhatsAppMedia stage,
        CancellationToken cancellationToken)
    {
        var request = context.Request;
        // The server's request limit already refuses more; a host without it is held to the same cap.
        using var body = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (body.Length + read > StageWhatsAppMedia.MaximumBytes)
            {
                return Problem(StatusCodes.Status413PayloadTooLarge, "The file is larger than 25 MiB.");
            }

            body.Write(chunk, 0, read);
        }

        var result = await stage.ExecuteAsync(
            RequireReaderId(context),
            providerMessageId,
            request.ContentType,
            request.Headers[WhatsAppApi.FileHashHeader].ToString(),
            request.Headers[WhatsAppApi.ContentSha256Header].ToString(),
            body.GetBuffer().AsMemory(0, (int)body.Length),
            cancellationToken);
        return result.Outcome switch
        {
            WhatsAppMediaOutcome.Stored => Results.Json(new WhatsAppMediaStoredResponse(result.StorageKey!)),
            WhatsAppMediaOutcome.UnknownMessage => Problem(StatusCodes.Status404NotFound, "Pegasus holds no such message."),
            WhatsAppMediaOutcome.UnsupportedType => Problem(StatusCodes.Status415UnsupportedMediaType, "Only JPEG, PNG, WebP and PDF files are kept."),
            WhatsAppMediaOutcome.NotWanted => Problem(StatusCodes.Status422UnprocessableEntity, "Files from this chat are not wanted."),
            _ => Problem(StatusCodes.Status422UnprocessableEntity, "The file's content does not match its hash.")
        };
    }

    private static string RequireReaderId(HttpContext context) =>
        context.User.FindFirstValue(WhatsAppApi.ReaderIdClaimType)
        ?? throw new InvalidOperationException("The authenticated WhatsApp reader identity is missing.");

    private static IResult Problem(int statusCode, string title) =>
        Results.Problem(statusCode: statusCode, title: title);
}
