using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Pegasus.Core.Identity;

namespace Pegasus.Web.WhatsApp;

/// <summary>
/// Authenticates <c>Authorization: Bearer &lt;token&gt;</c> against the
/// configured <c>WhatsApp:Readers:&lt;id&gt;:Token</c> entries. No cookie, no
/// session, no antiforgery: a staff browser cookie is never accepted here and
/// a reader token is never accepted anywhere else. Every configured token hash
/// is compared in fixed time, and every refused presentation is a security
/// event that never carries the token.
/// </summary>
internal sealed class WhatsAppBridgeAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    WhatsAppBridgeSettings settings,
    ISecurityEventWriter securityEvents,
    TimeProvider timeProvider)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    private const string Subject = "whatsapp-bridge";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (string.IsNullOrEmpty(header))
        {
            return AuthenticateResult.NoResult();
        }

        const string bearer = "Bearer ";
        var presented = header.StartsWith(bearer, StringComparison.OrdinalIgnoreCase)
            ? header[bearer.Length..].Trim()
            : null;
        var readerId = presented is null ? null : MatchReaderId(presented);
        if (readerId is null)
        {
            await DenyAsync("whatsapp_bridge_token_rejected");
            return AuthenticateResult.Fail("The WhatsApp reader's token is not valid.");
        }

        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, Subject),
                new Claim(WhatsAppApi.ReaderIdClaimType, readerId)
            ],
            Scheme.Name);
        return AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        if (string.IsNullOrEmpty(Request.Headers.Authorization.ToString()))
        {
            await DenyAsync("whatsapp_bridge_token_missing");
        }

        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = $"Bearer realm=\"{WhatsAppApi.Realm}\"";
        await Results.Problem(
                statusCode: StatusCodes.Status401Unauthorized,
                title: "The WhatsApp reader's token is missing or not valid.")
            .ExecuteAsync(Context);
    }

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties) =>
        Results.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "The WhatsApp reader's token may not perform this operation.")
            .ExecuteAsync(Context);

    /// <summary>
    /// Compares the SHA-256 hash of the presented token against every
    /// configured reader's hash in fixed time without early exit.
    /// </summary>
    private string? MatchReaderId(string presented)
    {
        if (settings.Credentials.Count == 0)
        {
            return null;
        }

        var presentedHash = SHA256.HashData(Encoding.UTF8.GetBytes(presented));
        string? matched = null;
        foreach (var credential in settings.Credentials)
        {
            if (CryptographicOperations.FixedTimeEquals(credential.TokenHash, presentedHash))
            {
                matched = credential.ReaderId;
            }
        }

        return matched;
    }

    private Task DenyAsync(string reasonCode) =>
        securityEvents.AppendAsync(
            new SecurityEvent(
                Guid.NewGuid(),
                SecurityEventType.Token,
                SecurityEventOutcome.Denied,
                Subject,
                timeProvider.GetUtcNow(),
                Context.TraceIdentifier,
                reasonCode),
            Context.RequestAborted);
}
