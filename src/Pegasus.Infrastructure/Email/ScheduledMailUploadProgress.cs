namespace Pegasus.Infrastructure.Email;

// A Worker invocation claims a booking once. It can reconcile an upload
// during that invocation, but never resumes an interrupted provider attempt.
// Keep session URLs within its scope. The SQL send journal retains the outcome.
internal sealed class ScheduledMailUploadProgress : IStaffMailUploadProgress
{
    private readonly Dictionary<(Guid Operation, Guid Attachment), StaffMailUploadSession> sessions = [];

    public Task<StaffMailUploadSession?> GetAsync(
        Guid operationId, Guid attachmentVersionId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(sessions.GetValueOrDefault((operationId, attachmentVersionId)));
    }

    public Task SaveAsync(Guid operationId, Guid attachmentVersionId, StaffMailUploadSession session,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        sessions[(operationId, attachmentVersionId)] = session;
        return Task.CompletedTask;
    }

    public Task CompleteAsync(Guid operationId, Guid attachmentVersionId, CancellationToken cancellationToken) =>
        SaveAsync(operationId, attachmentVersionId, new(null, DateTimeOffset.UnixEpoch, 0, true), cancellationToken);
}
