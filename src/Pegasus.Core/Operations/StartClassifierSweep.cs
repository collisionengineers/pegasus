using Pegasus.Core.Identity;

namespace Pegasus.Core.Operations;

public enum ClassifierSweepStartResult { Requested, Completed, Busy, Failed }

public interface IClassifierSweepStarter
{
    bool IsConfigured { get; }
    Task<ClassifierSweepStartResult> StartAsync(CancellationToken cancellationToken);
    void RecordAttempt(string actor, ClassifierSweepStartResult result);
}

public sealed class StartClassifierSweep(IClassifierSweepStarter starter)
{
    public bool IsConfigured => starter.IsConfigured;

    public async Task<ClassifierSweepStartResult> ExecuteAsync(ActionActor actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        StaffAuthorization.Require(actor, StaffAccessRight.ManageStaffAccounts);
        var result = await starter.StartAsync(cancellationToken);
        starter.RecordAttempt(actor.SubjectId, result);
        return result;
    }
}
