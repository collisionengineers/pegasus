using Pegasus.Core.Assessment;
using Pegasus.Core.Identity;
using Pegasus.Infrastructure.Glass;
using Pegasus.Web.Authentication;
using Pegasus.Web.Pages.Integrations.Glass;

namespace Pegasus.Web.Background;

/// <summary>
/// Continues saved Glass's returns on the one Web host that holds their protected state.
/// The queue's in-flight registry is process-local and requires a single Web instance.
/// </summary>
public sealed partial class GlassReturnRetryService(
    IServiceScopeFactory scopes,
    ProviderWorkQueue queue,
    GlassRepairEstimateAvailability availability,
    TimeProvider timeProvider,
    ILogger<GlassReturnRetryService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!availability.Enabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), timeProvider);
        try
        {
            do
            {
                await PassAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    internal async Task PassAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<GlassRetryCandidate> candidates;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            candidates = await scope.ServiceProvider.GetRequiredService<IGlassRepairEstimateSessionReader>()
                .ListGlassRetryCandidatesAsync(cancellationToken);
        }
        catch (Exception failure) when (!cancellationToken.IsCancellationRequested)
        {
            LogPassFailed(logger, failure);
            return;
        }

        foreach (var candidate in candidates)
        {
            if (queue.IsInFlight(candidate.Session.Id))
            {
                continue;
            }
            using var reservation = queue.Reserve(candidate.Session.Id);
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var services = scope.ServiceProvider;
                var account = await StaffAccountReader.ReadAsync(
                    services, candidate.Session.PegasusUserId, cancellationToken);
                var actor = account is { IsEnabled: true, Role: { } role }
                    ? ActionActor.Staff(candidate.Session.PegasusUserId, [role])
                    : null;
                var gateway = services.GetRequiredService<IGlassRepairEstimateGateway>();
                var step = await gateway.PrepareGlassRetryAsync(candidate.Session.Id, candidate.Session.Version,
                    candidate.UpdatedAtUtc, actor, force: false, cancellationToken);
                if (step.Continuation == GlassRepairEstimateContinuation.Import && actor is not null)
                {
                    var work = GlassSessionWork.For(actor, step);
                    if (reservation.Admit(work) == ProviderWorkAdmission.Full)
                    {
                        using var cap = new CancellationTokenSource(ProviderWorkService.TimeCap, timeProvider);
                        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, cap.Token);
                        await reservation.RunHereAsync(work, services, linked.Token);
                    }
                }
            }
            catch (GlassRepairEstimateSessionConflictException conflict)
                when (conflict.Conflict is GlassRepairEstimateSessionConflict.ActiveAccount
                    or GlassRepairEstimateSessionConflict.Version)
            {
                // An account in use or a newer session version gets the next pass.
            }
            catch (Exception failure) when (!cancellationToken.IsCancellationRequested)
            {
                LogSessionFailed(logger, candidate.Session.Id, failure);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Glass's return retry pass could not read sessions")]
    private static partial void LogPassFailed(ILogger logger, Exception failure);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Glass's return retry for session {SessionId} failed")]
    private static partial void LogSessionFailed(ILogger logger, Guid sessionId, Exception failure);
}
