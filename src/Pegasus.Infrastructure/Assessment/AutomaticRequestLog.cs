using Microsoft.Extensions.Logging;
using Pegasus.Core.Assessment;

namespace Pegasus.Infrastructure.Assessment;

internal sealed partial class AutomaticRequestLog(
    ILogger<AutomaticRequestLog> logger) : IAutomaticRequestLog
{
    public void StoredAnswerRegistrationChanged(
        Guid caseId,
        AutomaticRequestKind kind,
        string storedRegistration,
        string? currentRegistration)
    {
        LogStoredAnswerRegistrationChanged(
            logger,
            kind,
            caseId,
            storedRegistration,
            string.IsNullOrWhiteSpace(currentRegistration) ? "none" : currentRegistration);
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "The automatic {Kind} for case {CaseId} ended unavailable without recording its stored answer because the vehicle registration changed from {StoredRegistration} to {CurrentRegistration}")]
    private static partial void LogStoredAnswerRegistrationChanged(
        ILogger logger,
        AutomaticRequestKind kind,
        Guid caseId,
        string storedRegistration,
        string currentRegistration);
}
