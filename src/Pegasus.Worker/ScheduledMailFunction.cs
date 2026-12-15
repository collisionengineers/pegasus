using Microsoft.Azure.Functions.Worker;
using Pegasus.Core.Operations;

namespace Pegasus.Worker;

// The local offline profile has no Graph send transport.
public sealed class ScheduledMailFunction(DispatchScheduledMail? dispatch = null)
{
    [Function(nameof(ScheduledMailFunction))]
    public Task RunAsync(
        [TimerTrigger("%ScheduledMailSchedule%", RunOnStartup = false, UseMonitor = false)] TimerInfo timer,
        CancellationToken cancellationToken) =>
        dispatch?.ExecuteAsync(cancellationToken) ?? Task.CompletedTask;
}
