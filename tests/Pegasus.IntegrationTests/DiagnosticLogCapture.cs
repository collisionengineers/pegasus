using Microsoft.Extensions.Logging;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Captures what a logger was given - the formatted text, the structured
/// fields and the exception object - so a test can prove what an event
/// does not carry.
/// </summary>
internal sealed class DiagnosticLogCapture<T> : ILogger<T>
{
    public List<CapturedLogEntry> Entries { get; } = [];

    public bool Throws { get; set; }

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (Throws)
        {
            throw new InvalidOperationException("Logger provider failed.");
        }

        var fields = state is IEnumerable<KeyValuePair<string, object?>> pairs
            ? string.Join(';', pairs.Select(pair => $"{pair.Key}={pair.Value}"))
            : string.Empty;
        Entries.Add(new(logLevel, formatter(state, exception), fields, exception));
    }
}

internal sealed record CapturedLogEntry(
    LogLevel Level,
    string Message,
    string Fields,
    Exception? Exception);
