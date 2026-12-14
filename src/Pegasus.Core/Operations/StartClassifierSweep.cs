using Pegasus.Core.Identity;

namespace Pegasus.Core.Operations;

public enum ClassifierSweepStartResult { Requested, AlreadyRequested, Failed }

public interface IClassifierSweepStarter
{
    bool IsConfigured { get; }
    Task<ClassifierSweepStartResult> StartAsync(string actor, DateTimeOffset requestedAt, CancellationToken cancellationToken);
}

public interface IClassifierSweepLog
{
    void Requested(string actor, ClassifierSweepStartResult result);
}

public sealed class StartClassifierSweep(IClassifierSweepStarter starter, IClassifierSweepLog log, TimeProvider clock)
{
    public bool IsConfigured => starter.IsConfigured;

    public async Task<ClassifierSweepStartResult> ExecuteAsync(ActionActor actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        StaffAuthorization.Require(actor, StaffAccessRight.ManageStaffAccounts);
        var result = ClassifierSweepStartResult.Failed;
        try
        {
            result = await starter.StartAsync(actor.SubjectId, clock.GetUtcNow(), cancellationToken);
            return result;
        }
        finally
        {
            log.Requested(actor.SubjectId, result);
        }
    }
}
