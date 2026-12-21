using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.ApplicationInsights;

namespace Pegasus.Worker;

/// <summary>
/// Log filters for the worker process's own logs. <c>host.json</c> reaches only what the
/// Functions host itself writes, so anything the worker process logs is filtered here.
/// </summary>
public static class WorkerLogFilters
{
    /// <summary>
    /// The category whose failure line carries the whole SQL text, about 4 KB each. The
    /// exception is recorded separately, so the line adds only bytes.
    /// </summary>
    public const string EntityFrameworkCommandCategory = "Microsoft.EntityFrameworkCore.Database.Command";

    /// <summary>
    /// The category whose Error line (<c>SaveChangesFailed</c>) Entity Framework writes with the
    /// exception as soon as a save fails, before the caller can catch it. A store that retries a
    /// lost race (<c>StoreConcurrencyRetry</c>) would otherwise leave an exception in
    /// Application Insights, and the exceptions alert, for a race it handled. A failure no
    /// retry absorbs still ends the invocation, which records its exception.
    /// </summary>
    public const string EntityFrameworkUpdateCategory = "Microsoft.EntityFrameworkCore.Update";

    /// <summary>
    /// Drops the Entity Framework command and save-failure lines from Application Insights. The
    /// rules name the provider on purpose: the Application Insights provider already carries its
    /// own Warning rule, and a rule that names a provider beats one that does not.
    /// </summary>
    public static ILoggingBuilder ApplyWorkerLogFilters(this ILoggingBuilder logging) =>
        logging
            .AddFilter<ApplicationInsightsLoggerProvider>(EntityFrameworkCommandCategory, LogLevel.None)
            .AddFilter<ApplicationInsightsLoggerProvider>(EntityFrameworkUpdateCategory, LogLevel.None);
}
