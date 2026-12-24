namespace Pegasus.Core.PrincipalApi;

/// <summary>
/// One answered Principal API call whose credential was accepted: which
/// Principal and key made it, on which route, with what status and how long
/// the answer took. A request refused before a credential is accepted has no
/// Principal and is a security event instead.
/// </summary>
/// <param name="Route">The method and the route pattern, such as
/// <c>GET /api/principal/v1/cases/{reference}</c>.</param>
public sealed record PrincipalApiCall(
    Guid PrincipalId,
    string KeyId,
    DateTimeOffset CalledAtUtc,
    string Route,
    int StatusCode,
    TimeSpan Duration);

public interface IPrincipalApiCallWriter
{
    Task AppendAsync(PrincipalApiCall answered, CancellationToken cancellationToken);
}
