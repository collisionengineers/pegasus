using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Support;

namespace Pegasus.Core.Reports;

/// <summary>A confirmed report image and the print picture it needs.</summary>
public sealed record ReportPrintPictureCandidate(
    Guid CaseId, Guid DocumentId, Guid VersionId, string Sha256, long ContentLength,
    string MediaType, CaseAssetRotation Rotation, CaseAssetCrop Crop, bool Slot);

public enum ReportPrintPictureOutcome { Made, AlreadyKept, Unprintable }

public interface IListReportPrintPictureCandidates
{
    Task<IReadOnlyList<ReportPrintPictureCandidate>> ListAsync(int maximumItems, CancellationToken cancellationToken);
    void Defer(Guid versionId);
}

public interface IKeepReportPrintPicture
{
    Task<ReportPrintPictureOutcome> KeepAsync(ActionActor actor, ReportPrintPictureCandidate candidate, CancellationToken cancellationToken);
}

public sealed record PrepareReportPrintPicturesResult(int Candidates, int Prepared, int AlreadyKept, int Unprintable, int Failures, string? FirstFailure);

/// <summary>Prepares report print pictures one at a time before a report is drawn.</summary>
public sealed class PrepareReportPrintPictures(IListReportPrintPictureCandidates candidates, IKeepReportPrintPicture keeper)
{
    public const string ActorId = "report-print-pictures";

    public async Task<PrepareReportPrintPicturesResult> ExecuteAsync(int maximumItems, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumItems);
        var listed = await candidates.ListAsync(maximumItems, cancellationToken);
        var actor = ActionActor.SystemWorker(ActorId);
        var prepared = 0;
        var alreadyKept = 0;
        var unprintable = 0;
        var failures = 0;
        string? firstFailure = null;
        HashSet<Guid> deferred = [];
        foreach (var candidate in listed)
        {
            if (deferred.Contains(candidate.VersionId)) continue;
            try
            {
                var outcome = await keeper.KeepAsync(actor, candidate, cancellationToken);
                switch (outcome)
                {
                    case ReportPrintPictureOutcome.Made: prepared++; break;
                    case ReportPrintPictureOutcome.AlreadyKept: alreadyKept++; break;
                    case ReportPrintPictureOutcome.Unprintable:
                        unprintable++;
                        Defer(candidate.VersionId);
                        break;
                }
            }
            catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception)
                || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                failures++;
                firstFailure ??= ExceptionLogText.TypeOrSql(exception);
                Defer(candidate.VersionId);
            }
        }
        return new(listed.Count, prepared, alreadyKept, unprintable, failures, firstFailure);

        void Defer(Guid versionId)
        {
            deferred.Add(versionId);
            candidates.Defer(versionId);
        }
    }
}
