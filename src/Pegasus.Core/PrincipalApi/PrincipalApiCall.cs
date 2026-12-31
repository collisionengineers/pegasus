namespace Pegasus.Core.PrincipalApi;

/// <summary>
/// One answered Principal API call whose credential was accepted: which
/// Principal and key made it, on which route, what it asked for, with what
/// status and how long the answer took. A request refused before a credential
/// is accepted has no Principal and is a security event instead.
/// </summary>
/// <param name="Route">The method and the route pattern, such as
/// <c>GET /api/principal/v1/cases/{reference}</c>.</param>
/// <param name="RequestTarget">The path and query string asked for, such as
/// <c>/api/principal/v1/cases?since=2026-12-01</c>, cut to
/// <see cref="RequestTargetMaxLength"/> characters.</param>
public sealed record PrincipalApiCall(
    Guid PrincipalId,
    string KeyId,
    DateTimeOffset CalledAtUtc,
    string Route,
    string RequestTarget,
    int StatusCode,
    TimeSpan Duration)
{
    /// <summary>The caller chooses the text, so the record bounds it.</summary>
    public const int RequestTargetMaxLength = 2048;

    public string RequestTarget { get; } = RequestTarget is { Length: > RequestTargetMaxLength }
        ? RequestTarget[..RequestTargetMaxLength]
        : RequestTarget;
}

public interface IPrincipalApiCallWriter
{
    Task AppendAsync(PrincipalApiCall answered, CancellationToken cancellationToken);
}
