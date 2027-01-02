using System.Runtime.ExceptionServices;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;

namespace Pegasus.Core.Reports;

/// <summary>
/// The operation keys of the documents one press of Generate report may make
/// besides the report: its fee note, the Principal's own invoice and the
/// companions the Principal's rules require. A missing key makes none of
/// that kind.
/// </summary>
public sealed record CaseReportCompanionKeys(
    string? FeeNote,
    string? PrincipalInvoice,
    string? ImagePack,
    string? RepairSpec)
{
    public static CaseReportCompanionKeys None { get; } = new(null, null, null, null);
}

/// <summary>
/// One document of a press of Generate report: its request, and either the
/// result it answered or the exception it ended with. One document's failure
/// never hides another's result.
/// </summary>
public sealed record CaseReportPressDocument(
    GenerateCaseReportRequest Request,
    CaseReportGenerationResult? Result,
    Exception? Failure);

/// <summary>Whether a Case's report may be generated or sent for the named work.</summary>
public enum CaseReportActAccess
{
    Open,

    /// <summary>The Case was not found, or its assessment cannot be opened in its state.</summary>
    NotOpen,
}

/// <summary>
/// What the Case page's Generate and the Automation Actor's report acts share:
/// the reason each artifact's request records, a press of Generate report
/// (<see cref="GenerateReportAsync"/>: the report with the fee note, the
/// Principal's own invoice and the companion documents the Principal's rules
/// require, made together from one frozen generation), and the Automation
/// Actor's gate for generating or sending a report. Each caller presents each
/// document's outcome its own way; a companion that fails beside a report
/// that succeeded, or succeeds beside one that did not, is the caller's to
/// present.
/// </summary>
public sealed class CaseReportActs(
    IGetAssessmentAccess getAssessmentAccess,
    IReportRecipientSuggestionQueries dispatchFacts,
    TimeProvider timeProvider,
    IGenerateCaseReport generator)
{
    private readonly IGetAssessmentAccess getAssessmentAccess =
        getAssessmentAccess ?? throw new ArgumentNullException(nameof(getAssessmentAccess));
    private readonly IReportRecipientSuggestionQueries dispatchFacts =
        dispatchFacts ?? throw new ArgumentNullException(nameof(dispatchFacts));
    private readonly TimeProvider timeProvider =
        timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    private readonly IGenerateCaseReport generator =
        generator ?? throw new ArgumentNullException(nameof(generator));

    /// <summary>The reason one artifact's generation records.</summary>
    public static string ReasonFor(CaseReportArtifactKind kind) => kind switch
    {
        CaseReportArtifactKind.AssessmentReport => "Generate the immutable case report",
        CaseReportArtifactKind.FeeNote => "Generate the immutable fee note",
        CaseReportArtifactKind.RepairSpecification => "Generate the immutable Repair Spec",
        CaseReportArtifactKind.PrincipalInvoice => "Generate the immutable ULA Invoice",
        _ => "Generate the immutable images",
    };

    /// <summary>One artifact's generation request, with the reason its kind records.</summary>
    public static GenerateCaseReportRequest RequestFor(
        ActionActor actor,
        Guid caseId,
        long expectedCaseVersion,
        string leaseToken,
        string operationKey,
        CaseReportArtifactKind kind,
        Guid? targetGenerationId,
        CaseWorkSelector work) =>
        new(
            actor,
            caseId,
            expectedCaseVersion,
            leaseToken,
            operationKey,
            kind,
            ReasonFor(kind),
            targetGenerationId,
            work);

    /// <summary>
    /// The fee note a report request makes with it, under the same lease and
    /// version, from the generation <see cref="GenerateCaseReport.FeeNoteTargetOf"/>
    /// pairs it with; null when it pairs none, as for a report that could not
    /// be frozen or drawn.
    /// </summary>
    public static GenerateCaseReportRequest? FeeNoteRequestAfter(
        GenerateCaseReportRequest report,
        CaseReportGenerationResult result,
        string feeNoteOperationKey)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(result);
        return CompanionAfter(
            report,
            CaseReportArtifactKind.FeeNote,
            GenerateCaseReport.FeeNoteTargetOf(report.Kind, result.Generation),
            feeNoteOperationKey);
    }

    /// <summary>
    /// The Principal's own invoice (the ULA Invoice) a report request makes
    /// with it after its fee note, under the same lease and version, from the
    /// generation <see cref="GenerateCaseReport.PrincipalInvoiceTargetOf"/>
    /// pairs it with; null when it pairs none. <paramref name="result"/>
    /// holds the generation the report froze or replayed.
    /// </summary>
    public static GenerateCaseReportRequest? PrincipalInvoiceRequestAfter(
        GenerateCaseReportRequest report,
        CaseReportGenerationResult result,
        string principalInvoiceOperationKey)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(result);
        return CompanionAfter(
            report,
            CaseReportArtifactKind.PrincipalInvoice,
            GenerateCaseReport.PrincipalInvoiceTargetOf(report.Kind, result.Generation),
            principalInvoiceOperationKey);
    }

    /// <summary>
    /// The companion documents a report request makes with it after its fee
    /// note and the Principal's own invoice, under the same lease and version:
    /// each one Send report would require and is neither stored nor recorded
    /// on its way to Box yet, as
    /// <see cref="ReportDispatchPolicy.Plan"/> reads the Principal's rules for
    /// the Case now, the images before the Repair Spec. None unless
    /// <paramref name="report"/> asked for the report and
    /// <paramref name="result"/> holds the generation the report froze or
    /// replayed (<see cref="GenerateCaseReport.CarriesItsReport"/>), whether
    /// or not the report's filing is confirmed yet. Images are not asked of a
    /// generation that froze none.
    /// </summary>
    public async Task<IReadOnlyList<GenerateCaseReportRequest>> RequiredCompanionRequestsAfterAsync(
        GenerateCaseReportRequest report,
        CaseReportGenerationResult result,
        Func<CaseReportArtifactKind, string> operationKeyFor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(operationKeyFor);
        var generation = result.Generation;
        if (report.Kind != CaseReportArtifactKind.AssessmentReport
            || !GenerateCaseReport.CarriesItsReport(generation))
        {
            return [];
        }
        var facts = await dispatchFacts.GetAsync(report.CaseId, report.Work, cancellationToken).ConfigureAwait(false);
        if (facts is null)
        {
            return [];
        }
        var plan = ReportDispatchPolicy.Plan(
            facts with
            {
                ConfirmedArtifacts =
                [
                    .. generation.Artifacts
                        .Where(CaseReportDeliveryPolicy.IsDeliverable)
                        .Select(artifact => artifact.Kind)
                ],
            },
            timeProvider.GetUtcNow());
        return
        [
            .. RequiredCompanionKinds(plan.MissingCompanions, generation.Snapshot.Images.Count)
                .Select(kind => CompanionAfter(report, kind, generation.Id, operationKeyFor(kind))!)
        ];
    }

    /// <summary>
    /// Whether nothing is left of a request that froze <paramref name="generation"/>: its document
    /// is stored or recorded on its way to Box and, for a press of Generate report, so is every
    /// companion it made under <paramref name="keys"/>, and the same press would make none now. A
    /// generation that has gone stale is asked for the fee note and the Principal's own invoice its
    /// frozen report owes, not for what the Principal's rules ask now: no press can make those from it.
    /// </summary>
    public async Task<bool> IsCompleteAsync(
        GenerateCaseReportRequest request,
        CaseReportCompanionKeys keys,
        CaseReportGenerationRecord generation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(generation);
        string?[] made = [request.OperationKey, keys.FeeNote, keys.PrincipalInvoice, keys.ImagePack, keys.RepairSpec];
        if (!generation.Artifacts.Any(artifact => artifact.OperationKey == request.OperationKey)
            || generation.Artifacts.Any(artifact => made.Contains(artifact.OperationKey)
                && !CaseReportDeliveryPolicy.IsDeliverable(artifact)))
        {
            return false;
        }
        if (request.Kind != CaseReportArtifactKind.AssessmentReport)
        {
            return true;
        }

        // The work the report was made for, whichever work is the Case's current one now.
        var work = generation.WorkKind == CaseWorkKind.Audit ? CaseWorkSelector.Current : CaseWorkSelector.Primary;
        // A stale generation pairs no companion, so the two its own frozen report owes are read as
        // before it went stale; the rules' companions are read from it as it stands, and are none.
        var pressed = generation with { State = CaseReportGenerationState.Confirmed };
        return GenerateCaseReport.FeeNoteTargetOf(request.Kind, pressed) is null
            && GenerateCaseReport.PrincipalInvoiceTargetOf(request.Kind, pressed) is null
            && (await RequiredCompanionRequestsAfterAsync(
                request with { Work = work },
                new CaseReportGenerationResult(CaseReportGenerationOutcome.Generated, generation, []),
                _ => string.Empty,
                cancellationToken).ConfigureAwait(false)).Count == 0;
    }

    /// <summary>
    /// One press of Generate report. The report is prepared first: frozen,
    /// looked up in custody and drawn as any request is. A report that is not
    /// frozen or not drawn answers alone, and makes no companion. Once it is
    /// drawn (or answered from a generation it froze or replayed), its filing
    /// goes on as its own task while each companion due with it is prepared in
    /// turn, the fee note, then the Principal's own invoice, then the required
    /// companions with the images before the Repair Spec, each one's filing
    /// going on as its own task once it is drawn. Which companions are due is
    /// read from the generation the report froze or replayed. The press then
    /// waits for every filing and answers one document per request in that
    /// order, each with its own result or the exception it ended with: a
    /// failure never cancels or hides another document. A missing key in
    /// <paramref name="keys"/> makes none of that kind.
    /// </summary>
    /// <remarks>
    /// The press opens the custody batch its filings share, in its own flow,
    /// and leaves it only after every filing has ended. A fault reading the
    /// dispatch facts is thrown once every filing already started has ended.
    /// </remarks>
    public async Task<IReadOnlyList<CaseReportPressDocument>> GenerateReportAsync(
        GenerateCaseReportRequest report,
        CaseReportCompanionKeys keys,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(keys);
        if (report.Kind != CaseReportArtifactKind.AssessmentReport)
        {
            throw new ArgumentException("A press of Generate report starts with the report.", nameof(report));
        }

        // One custody batch around the report and its companions: the Case
        // folder is proved once for them all (#1952) and their document
        // numbers are taken in turn.
        await using var batch = generator.BeginBatch();
        var started = new List<StartedDocument>(5);
        ExceptionDispatchInfo? stopped = null;
        try
        {
            var reportWithFeeNote = report with
            {
                FeeNoteOperationKey = string.IsNullOrWhiteSpace(keys.FeeNote) ? null : keys.FeeNote,
            };
            var generation = await StartAsync(reportWithFeeNote, started, cancellationToken).ConfigureAwait(false);
            if (GenerateCaseReport.CarriesItsReport(generation))
            {
                var frozen = new CaseReportGenerationResult(CaseReportGenerationOutcome.Pending, generation, []);
                if (KeyFor(generation, CaseReportArtifactKind.FeeNote, keys.FeeNote) is { } feeNoteKey
                    && FeeNoteRequestAfter(report, frozen, feeNoteKey) is { } feeNote)
                {
                    await StartAsync(feeNote, started, cancellationToken).ConfigureAwait(false);
                }
                if (KeyFor(generation, CaseReportArtifactKind.PrincipalInvoice, keys.PrincipalInvoice) is { } invoiceKey
                    && PrincipalInvoiceRequestAfter(report, frozen, invoiceKey) is { } invoice)
                {
                    await StartAsync(invoice, started, cancellationToken).ConfigureAwait(false);
                }
                if (!string.IsNullOrWhiteSpace(keys.ImagePack) || !string.IsNullOrWhiteSpace(keys.RepairSpec))
                {
                    var companions = await RequiredCompanionRequestsAfterAsync(
                        report,
                        frozen,
                        kind => KeyFor(
                            generation,
                            kind,
                            kind == CaseReportArtifactKind.ImagePack ? keys.ImagePack : keys.RepairSpec) ?? string.Empty,
                        cancellationToken).ConfigureAwait(false);
                    foreach (var companion in companions)
                    {
                        if (!string.IsNullOrWhiteSpace(companion.OperationKey))
                        {
                            await StartAsync(companion, started, cancellationToken).ConfigureAwait(false);
                        }
                    }
                }
            }
        }
        catch (Exception exception)
        {
            stopped = ExceptionDispatchInfo.Capture(exception);
        }

        var documents = new CaseReportPressDocument[started.Count];
        for (var index = 0; index < started.Count; index++)
        {
            var document = started[index];
            try
            {
                documents[index] = new(document.Request, await document.Run.ConfigureAwait(false), null);
            }
            catch (Exception exception)
            {
                documents[index] = new(document.Request, null, exception);
            }
        }
        stopped?.Throw();
        return documents;
    }

    /// <summary>
    /// The key a companion of a press is made under, or null when the caller
    /// passed none (that kind is not made). A companion the generation already
    /// holds unconfirmed (an earlier press filed its report late, or not at
    /// all) is made again under the key it was frozen with, which is its
    /// recovery identity; a caller cannot know that key until the report is
    /// confirmed.
    /// </summary>
    private static string? KeyFor(
        CaseReportGenerationRecord generation, CaseReportArtifactKind kind, string? passed) =>
        string.IsNullOrWhiteSpace(passed)
            ? null
            : generation.Artifacts.FirstOrDefault(artifact =>
                artifact.Kind == kind && artifact.Status != CaseReportArtifactStatus.Confirmed)?.OperationKey
                ?? passed;

    /// <summary>
    /// The generation a press left, as its documents' results read it: the
    /// first generation answered, with each document's own artifact as that
    /// document's result holds it. The documents file together, so each
    /// result reads the generation as it stood when that one ended.
    /// </summary>
    public static CaseReportGenerationRecord? GenerationAfter(IReadOnlyList<CaseReportPressDocument> documents)
    {
        ArgumentNullException.ThrowIfNull(documents);
        CaseReportGenerationRecord? merged = null;
        foreach (var document in documents)
        {
            if (document.Result?.Generation is not { } generation)
            {
                continue;
            }
            if (merged is null)
            {
                merged = generation;
                continue;
            }
            var own = generation.Id == merged.Id
                ? generation.Artifacts.FirstOrDefault(artifact => artifact.Kind == document.Request.Kind)
                : null;
            if (own is null)
            {
                continue;
            }
            merged = merged with
            {
                Artifacts =
                [
                    .. merged.Artifacts
                        .Where(artifact => artifact.Kind != own.Kind)
                        .Append(own)
                        .OrderBy(artifact => artifact.Kind)
                ],
            };
        }
        return merged;
    }

    /// <summary>
    /// Starts one document of a press and waits until it is drawn, or has
    /// answered without drawing. Answers the generation it froze or replayed,
    /// or null when it ended without one; its filing goes on in
    /// <paramref name="started"/>.
    /// </summary>
    private async Task<CaseReportGenerationRecord?> StartAsync(
        GenerateCaseReportRequest request,
        List<StartedDocument> started,
        CancellationToken cancellationToken)
    {
        var drawn = new TaskCompletionSource<CaseReportGenerationRecord>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Task<CaseReportGenerationResult> run;
        try
        {
            run = generator.ExecuteAsync(request, generation => drawn.TrySetResult(generation), cancellationToken);
        }
        catch (Exception exception)
        {
            run = Task.FromException<CaseReportGenerationResult>(exception);
        }
        started.Add(new(request, run));
        await Task.WhenAny(drawn.Task, run).ConfigureAwait(false);
        if (drawn.Task.IsCompletedSuccessfully)
        {
            return await drawn.Task.ConfigureAwait(false);
        }
        return run.IsCompletedSuccessfully
            ? (await run.ConfigureAwait(false)).Generation
            : null;
    }

    /// <summary>One document a press started, with the task that ends when its filing does.</summary>
    private sealed record StartedDocument(
        GenerateCaseReportRequest Request,
        Task<CaseReportGenerationResult> Run);

    /// <summary>
    /// Of the companions a plan finds missing, the ones a report request makes,
    /// in the order it makes them: the images, when the generation froze any,
    /// then the Repair Spec. The Case page offers Generate report again while
    /// one of these is outstanding.
    /// </summary>
    public static IReadOnlyList<CaseReportArtifactKind> RequiredCompanionKinds(
        IReadOnlyCollection<CaseReportArtifactKind> missing,
        int frozenImageCount)
    {
        ArgumentNullException.ThrowIfNull(missing);
        var kinds = new List<CaseReportArtifactKind>(2);
        if (missing.Contains(CaseReportArtifactKind.ImagePack) && frozenImageCount > 0)
        {
            kinds.Add(CaseReportArtifactKind.ImagePack);
        }
        if (missing.Contains(CaseReportArtifactKind.RepairSpecification))
        {
            kinds.Add(CaseReportArtifactKind.RepairSpecification);
        }
        return kinds;
    }

    /// <summary>A companion's request under the report's own lease, version and work, when it has a target.</summary>
    private static GenerateCaseReportRequest? CompanionAfter(
        GenerateCaseReportRequest report,
        CaseReportArtifactKind kind,
        Guid? target,
        string operationKey) =>
        target is { } generationId
            ? RequestFor(
                report.Actor,
                report.CaseId,
                report.ExpectedCaseVersion,
                report.LeaseToken,
                operationKey,
                kind,
                generationId,
                report.Work)
            : null;

    /// <summary>
    /// The Automation Actor's report gate, as the Case page's: an assessment
    /// that opens. An assessment that opens is never read-only, so no
    /// read-only exception follows.
    /// </summary>
    public async Task<CaseReportActAccess> GetAccessAsync(
        ActionActor actor,
        Guid caseId,
        CancellationToken cancellationToken)
    {
        var access = await getAssessmentAccess.ExecuteAsync(new(caseId, actor), cancellationToken);
        return access is null || !access.CanOpen
            ? CaseReportActAccess.NotOpen
            : CaseReportActAccess.Open;
    }
}
