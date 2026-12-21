using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Operations;

namespace Pegasus.Worker;

// The local offline profile has no Graph send transport.
public sealed class ScheduledMailFunction(IServiceScopeFactory scopes, DispatchScheduledMail? dispatch = null)
{
    [Function(nameof(ScheduledMailFunction))]
    public Task RunAsync(
        [TimerTrigger("%ScheduledMailSchedule%", RunOnStartup = false, UseMonitor = false)] TimerInfo timer,
        CancellationToken cancellationToken) =>
        dispatch?.ExecuteAsync(DispatchInScopeAsync, cancellationToken) ?? Task.CompletedTask;

    private async Task DispatchInScopeAsync(ScheduledMail item, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<DispatchScheduledMail>().ExecuteItemAsync(item, cancellationToken);
    }
}
