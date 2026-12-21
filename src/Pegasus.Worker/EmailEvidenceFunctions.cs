using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using Pegasus.Core.Identity;
using Pegasus.Core.Workflow;

namespace Pegasus.Worker;

public sealed partial class SentEvidencePollFunction(
    PollSentEvidence pollSentEvidence,
    ICheckScheduledMail checkScheduledMail,
    ILogger<SentEvidencePollFunction> logger)
{
    private static readonly ActionActor WorkerActor =
        ActionActor.SystemWorker("sent-evidence-poll");

    [Function(nameof(SentEvidencePollFunction))]
    public async Task RunAsync(
        [TimerTrigger("%SentEvidencePollSchedule%", RunOnStartup = false, UseMonitor = false)] TimerInfo timer,
        CancellationToken cancellationToken)
    {
        using (var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            budget.CancelAfter(TimeSpan.FromSeconds(10));
            try { await checkScheduledMail.ExecuteAsync(budget.Token); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                LogCheckFailed(logger, exception);
            }
        }
        var result = await pollSentEvidence.ExecuteBatchAsync(
            maximumMailboxes: 25,
            maximumPages: 5,
            maximumItemsPerPage: 50,
            WorkerActor,
            cancellationToken);
        // A mailbox that failed is a Warning so it reaches App Insights; the
        // Worker's Information lines do not (#1897).
        LogPollOutcome(
            logger,
            result.FirstFailure is null ? LogLevel.Information : LogLevel.Warning,
            result.MailboxesAttempted,
            result.MailboxesFailed,
            result.PagesRead,
            result.ItemsHandled,
            result.ReportEvidenceRetained,
            result.FirstFailure);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A scheduled Sent Items check failed.")]
    private static partial void LogCheckFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        Message = "Polled {MailboxCount} approved Sent mailboxes ({FailureCount} failed), read {PageCount} pages, handled {ItemCount} immutable items, and retained {ReportEvidenceCount} report evidence items. First failure: {FirstFailure}. No outbound email was sent and no receipt or delivery was claimed.")]
    private static partial void LogPollOutcome(
        ILogger logger,
        LogLevel level,
        int mailboxCount,
        int failureCount,
        int pageCount,
        int itemCount,
        int reportEvidenceCount,
        string? firstFailure);
}
