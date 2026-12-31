using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Reports;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace Pegasus.Core.Lifecycle;

/// <summary>
/// What Create audit and Undo audit share. Each changes whether the primary
/// report is the first of two, and so which court parts it omits: an unsent
/// report the change affects is made again with it, and one that has been
/// sent or may have left is kept as issued.
/// </summary>
public interface IAuditWorkRequest
{
    Guid CaseId { get; }
    long ExpectedVersion { get; }
    ActionActor Actor { get; }

    /// <summary>The caller's edit session carries on after the act.</summary>
    bool ContinuesSession { get; }

    /// <summary>The caller may render the replacement; without it an affected report only goes stale.</summary>
    bool RendersReplacement { get; }

    /// <summary>The caller was shown which report is replaced, or that none is.</summary>
    bool ConfirmsReplacement { get; }

    Guid? ConfirmedReplacement { get; }
}

public enum AuditPrimaryReportIntent { None, Stale, Replace }
public enum AuditPrimaryReportObservation { NotMade, Made, Pending, Failed }

public sealed record AuditReplacementDocument(
    CaseReportArtifactKind Kind,
    CaseReportGenerationOutcome? Outcome,
    Guid? GenerationId,
    IReadOnlyList<AssessmentReadinessItem> Reasons,
    CaseReportArtifactFiling? Filing = null,
    string? FailureCode = null,
    bool IsRecorded = false,
    string? FailureMessage = null,
    bool PressFailed = false)
{
    [JsonIgnore]
    public Exception? Failure { get; init; }
}

/// <summary>What either act did to the primary report. The session tokens are never written to history.</summary>
public abstract record AuditPrimaryReportResult(bool IsReplay)
{
    public AuditPrimaryReportIntent Intent { get; init; }
    public AuditPrimaryReportObservation Observed { get; init; } = AuditPrimaryReportObservation.NotMade;
    [JsonIgnore]
    public string? IssuedSessionToken { get; init; }
    [JsonIgnore]
    public string? RetainedSessionToken { get; init; }
    public long CommittedVersion { get; init; }
    [JsonIgnore]
    public Exception? PressFailure { get; init; }
    public IReadOnlyList<AuditReplacementDocument> ReplacementDocuments { get; init; } = [];

    /// <summary>Whether the act has nothing left to do: a replacement it asked for is recorded.</summary>
    [JsonIgnore]
    public bool IsComplete =>
        Intent != AuditPrimaryReportIntent.Replace || Observed == AuditPrimaryReportObservation.Made;
}

/// <summary>
/// Stable retry keys accepted by the existing report page. One Audit can be
/// created and undone once each, so its id and the act name a press.
/// </summary>
public static class AuditReplacementKeys
{
    public static string For(Guid auditWorkId, CaseReportArtifactKind kind) =>
        Key("create-audit-first", auditWorkId, kind);

    public static string ForUndo(Guid auditWorkId, CaseReportArtifactKind kind) =>
        Key("undo-audit-first", auditWorkId, kind);

    private static string Key(string act, Guid auditWorkId, CaseReportArtifactKind kind) =>
        new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"{act}/{auditWorkId:N}/{kind}"))[..16]).ToString("N");
}

/// <summary>
/// The press of Generate report that replaces the primary report after either
/// act has committed. A failed press never undoes the act.
/// </summary>
internal sealed record AuditReplacementPress(
    AuditPrimaryReportObservation Observed,
    IReadOnlyList<AuditReplacementDocument> Documents,
    Exception? Failure = null)
{
    /// <summary>
    /// Presses when the act just committed asks for a replacement; null when
    /// it does not, or is a replay. <paramref name="readCommitted"/> repeats
    /// the act under its own key, which answers with the documents recorded.
    /// </summary>
    internal static async Task<AuditReplacementPress?> RunAsync(
        CaseReportActs reportActs,
        IAuditWorkRequest request,
        string editLeaseToken,
        AuditPrimaryReportResult committed,
        Func<CaseReportArtifactKind, string> keyFor,
        Func<Task<AuditPrimaryReportResult>> readCommitted,
        CancellationToken cancellationToken)
    {
        if (committed.IsReplay || committed.Intent != AuditPrimaryReportIntent.Replace)
        {
            return null;
        }

        var report = CaseReportActs.RequestFor(request.Actor, request.CaseId, committed.CommittedVersion,
            committed.IssuedSessionToken ?? editLeaseToken, keyFor(CaseReportArtifactKind.AssessmentReport),
            CaseReportArtifactKind.AssessmentReport, null, CaseWorkSelector.Primary);
        var keys = new CaseReportCompanionKeys(
            keyFor(CaseReportArtifactKind.FeeNote),
            keyFor(CaseReportArtifactKind.PrincipalInvoice),
            keyFor(CaseReportArtifactKind.ImagePack),
            keyFor(CaseReportArtifactKind.RepairSpecification));
        try
        {
            var press = await reportActs.GenerateReportAsync(report, keys, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var documents = press.Select(document =>
            {
                var artifact = document.Result?.Generation?.Artifacts.SingleOrDefault(item => item.Kind == document.Request.Kind);
                return new AuditReplacementDocument(document.Request.Kind, document.Result?.Outcome,
                    document.Result?.Generation?.Id, document.Result?.Reasons ?? [], artifact?.Filing,
                    artifact?.FailureCode,
                    artifact is not null && CaseReportDeliveryPolicy.IsDeliverable(artifact),
                    document.Failure is ReportRenderRejectedException rejected ? rejected.Message : null,
                    document.Failure is not null) { Failure = document.Failure };
            }).ToArray();
            if (documents.Any(document => document.Failure is not null))
            {
                // A renderer may throw after its artifact was frozen. Recover
                // that row exactly as a replay does, retaining the fresh fault.
                var recorded = await readCommitted();
                documents = documents.Select(document => recorded.ReplacementDocuments
                    .FirstOrDefault(item => item.Kind == document.Kind) is { } saved
                        ? document with { GenerationId = saved.GenerationId, Filing = saved.Filing,
                            FailureCode = saved.FailureCode, IsRecorded = saved.IsRecorded }
                        : document).ToArray();
            }
            return new(Observe(documents), documents);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var recorded = await readCommitted();
                return new(recorded.Observed, recorded.ReplacementDocuments, exception);
            }
            catch (Exception observationFailure) when (!cancellationToken.IsCancellationRequested)
            {
                return new(AuditPrimaryReportObservation.NotMade, [], new AggregateException(exception, observationFailure));
            }
        }
    }

    private static AuditPrimaryReportObservation Observe(AuditReplacementDocument[] documents)
    {
        var made = documents.FirstOrDefault(item => item.Kind == CaseReportArtifactKind.AssessmentReport);
        return made is null ? AuditPrimaryReportObservation.NotMade
            : made.IsRecorded ? AuditPrimaryReportObservation.Made
            : made.PressFailed || made.Filing == CaseReportArtifactFiling.StorageFailed
                || made.Outcome == CaseReportGenerationOutcome.Failed
                ? AuditPrimaryReportObservation.Failed
            : made.Filing == CaseReportArtifactFiling.NotProduced
                || made.Outcome is CaseReportGenerationOutcome.NotReady or CaseReportGenerationOutcome.NotFound
                ? AuditPrimaryReportObservation.NotMade : AuditPrimaryReportObservation.Pending;
    }
}
