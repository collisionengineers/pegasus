namespace Pegasus.Web.Presentation;

/// <summary>
/// The sentence a refusal states to staff. An <see cref="ArgumentException"/>
/// made with a parameter name carries .NET's " (Parameter '...')" trailer on
/// its message, which is program text and not part of the sentence.
/// </summary>
internal static class RefusalText
{
    /// <summary><paramref name="exception"/>'s own sentence without the parameter trailer.</summary>
    internal static string WithoutParameterTail(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception is ArgumentException { ParamName: { Length: > 0 } parameterName } argument
            ? WithoutParameterTail(argument.Message, parameterName)
            : exception.Message;
    }

    /// <summary><paramref name="message"/> without the trailer for <paramref name="parameterName"/>.</summary>
    internal static string WithoutParameterTail(string message, string? parameterName) =>
        string.IsNullOrEmpty(parameterName)
            ? message
            : message.Replace($" (Parameter '{parameterName}')", string.Empty, StringComparison.Ordinal);
}
