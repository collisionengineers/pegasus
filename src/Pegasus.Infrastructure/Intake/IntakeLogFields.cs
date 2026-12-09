using System.Net;

namespace Pegasus.Infrastructure.Intake;

/// <summary>
/// The only exception facts an intake diagnostic may carry: type names and a
/// numeric HTTP status. Messages, nested exceptions and response text are
/// provider-supplied and are never logged.
/// </summary>
internal static class IntakeLogFields
{
    public static string TypeName(Exception exception) =>
        exception.GetType().FullName ?? exception.GetType().Name;

    public static string RootTypeName(Exception exception) =>
        TypeName(exception.GetBaseException());

    public static string HttpStatus(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException { StatusCode: HttpStatusCode status })
            {
                return $"{(int)status}";
            }
        }

        return "none";
    }
}
