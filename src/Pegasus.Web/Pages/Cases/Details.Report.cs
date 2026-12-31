using System.Globalization;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Operations;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;
using Pegasus.Web.Presentation;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Net.Http.Headers;
using Pegasus.Core.AiWork;
using Pegasus.Core.Actors;
using Pegasus.Core.Address;
using Pegasus.Core.Documents;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Vehicle;
using Pegasus.Infrastructure.Glass;
using Pegasus.Infrastructure.Email;
using EstimateVatLabels = Pegasus.Web.Presentation.CaseWorkspaceLabels.EstimateVat;
using GlassLabels = Pegasus.Web.Presentation.CaseWorkspaceLabels.GlassSession;
using FrameLabels = Pegasus.Web.Presentation.CaseWorkspaceLabels.Frame;
using Labels = Pegasus.Web.Presentation.OperatorLabels;
using EditorLabels = Pegasus.Web.Presentation.CaseWorkspaceLabels.Editors;

namespace Pegasus.Web.Pages.Cases;

/// <summary>
/// The Settlement and Report sections' read helpers (v26 § Settlement,
/// § Report): how an assessment value prints, the figures strip, and the
/// report's title and content line.
/// Values only — every rule they read belongs to the vocabulary or the
/// report projection.
/// </summary>
public sealed partial class DetailsModel
{
    private static readonly CultureInfo Pounds = CultureInfo.GetCultureInfo("en-GB");

    /// <summary>
    /// The recorded value a field's box and its control both show, reading and
    /// editing alike (operator, 23 September 2026): the value as recorded,
    /// with its source tag. A recorded value is the Case's value whoever
    /// recorded it (operator, 25 September 2026).
    /// </summary>
    public AssessmentFieldValue? ShownAssessment(string path) => Assessment?.Field(path);

    /// <summary>Whether the value shown at <paramref name="path"/> is absent.</summary>
    public bool AssessmentIsAbsent(string path) =>
        string.IsNullOrWhiteSpace(ShownAssessment(path)?.Value);

    /// <summary>
    /// The shown value as an operator reads it: money as pounds, a flag as
    /// Yes/No, a date as "14 Jul 2026", a code as words, else the text; the
    /// record's absent word when nothing is held.
    /// </summary>
    public string AssessmentDisplay(string path) =>
        DisplayAssessmentValue(path, ShownAssessment(path)?.Value);

    /// <summary>The source tag of the value shown at <paramref name="path"/>; none for a staff value.</summary>
    public OperatorLabels.SourceTagWord? AssessmentSourceTag(string path) =>
        OperatorLabels.SourceTag(ShownAssessment(path));

    /// <summary>
    /// The Case's saved PAV commentary switch ("1" or "0" on the first line)
    /// and text (everything after the first newline), carried forward without
    /// JSON braces inside the Overview save form.
    /// </summary>
    public string PavCommentarySaved =>
        (CaseReportContentSwitches.IsOn(
            AssessmentVocabulary.ReportValuationCommentary,
            Assessment?.Field(AssessmentVocabulary.ReportValuationCommentary)?.Value) ? "1" : "0")
        + "\n"
        + (Assessment?.Field(AssessmentVocabulary.ReportValuationCommentaryText)?.Value ?? string.Empty);

    /// <summary>
    /// The section of this Case a report blocker links to: the one that clears
    /// it when this Case shows it (Original report is a standalone Audit's
    /// only); null otherwise.
    /// </summary>
    public string? BlockerSectionKey(AssessmentReadinessItem item) =>
        CaseWorkspaceLabels.Report.BlockerSection(item) is { } key && (key != "original-report" || IsAuditCase)
            ? key
            : null;

    /// <summary>
    /// The control a repairer VAT blocker opens edit mode on (issue 898):
    /// the Repair Spec section is claimed on the Current spec and the control
    /// that clears the blocker takes focus. Null when the blocker names no
    /// control, or this viewer cannot open the Repair Spec for editing now,
    /// where the blocker jumps to the section instead. The claim is offered
    /// outside an edit session, so the section is not yet editable: the
    /// assessment access the section would edit under once claimed decides.
    /// </summary>
    public string? BlockerEditFocus(AssessmentReadinessItem? item) =>
        item is not null
        && CurrentSpecification is not null
        && SectionOffersEdit("estimate")
        && AssessmentCanOpen
        && !AssessmentIsReadOnly
            ? CaseWorkspaceLabels.Report.BlockerFocus(item)
            : null;

    /// <summary>
    /// Whether a blocker sends this viewer to Accounts: the Sign-off
    /// Engineer's name and signature are set there, by an Administrator
    /// (operator, 26 September 2026). For anyone else it links nowhere.
    /// Choosing the Sign-off Engineer is Case details' instead.
    /// </summary>
    public bool BlockerOpensAccounts(AssessmentReadinessItem item) =>
        item.Requirement == CaseReportReadiness.SignatoryRequirement
        && item != CaseReportReadiness.SignOffEngineerNotChosen
        && User.IsInRole(StaffRoleNames.Administrator);

    /// <summary>The same reading over any raw value the vocabulary defines at <paramref name="path"/>.</summary>
    public static string DisplayAssessmentValue(string path, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return OperatorLabels.CaseWorkspace.AbsentValue;
        }

        var definition = AssessmentVocabulary.Definitions.GetValueOrDefault(path);
        return definition?.Type switch
        {
            AssessmentFieldType.Money => decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var money)
                ? FormatPounds(money)
                : raw,
            AssessmentFieldType.Flag => string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase) ? "Yes" : "No",
            AssessmentFieldType.Date => DateOnly.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                ? date.ToString("d MMM yyyy", CultureInfo.InvariantCulture)
                : raw,
            AssessmentFieldType.Enumerated => CodeWords(raw),
            _ => raw
        };
    }

    /// <summary>A vocabulary code as words: "total_loss" reads "Total loss"; "N/A" stays.</summary>
    public static string CodeWords(string code)
    {
        if (string.IsNullOrWhiteSpace(code) || !code.Contains('_') && code.Length <= 3)
        {
            return code;
        }
        var spaced = code.Replace('_', ' ');
        return char.ToUpperInvariant(spaced[0]) + spaced[1..];
    }

    public static string FormatPounds(decimal value) => "£" + value.ToString("N2", Pounds);

    /// <summary>The agreed fee as a figure, if one is recorded.</summary>
    public decimal? AgreedFeeFigure =>
        decimal.TryParse(Assessment?.Field(AssessmentVocabulary.AgreedFee)?.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var fee)
            ? fee
            : null;

    /// <summary>
    /// The fee note the Fee tab reads (v28 P24): the agreed fee, the VAT the
    /// report charges on it and their total. The rate is the report
    /// contract's own, so the tab and the printed fee note agree.
    /// </summary>
    public (decimal Net, decimal Vat, decimal Total)? FeeNote
    {
        get
        {
            if (AgreedFeeFigure is not { } net)
            {
                return null;
            }
            var vat = decimal.Round(net * AssessmentReportContract.FeeVatRate, 2, MidpointRounding.AwayFromZero);
            return (net, vat, net + vat);
        }
    }

    /// <summary>
    /// Whether the report this work would generate next is a Garage
    /// authorisation and invoice Audit's initial report
    /// (<see cref="Pegasus.Core.Lifecycle.GarageAuthorisationPolicy.MakesInitialReport"/>),
    /// as the report's inputs read it; false when they were not read.
    /// Whether the current generation is one is
    /// <see cref="CaseReportGenerationRecord.IsInitial"/>.
    /// </summary>
    public bool NextReportIsInitial { get; private set; }

    /// <summary>
    /// The name the report would be attached under
    /// (v28 P23), read from the same policy and the same generation the send
    /// names it with, so the form states what pressing Send report will send.
    /// </summary>
    public string ReportDeliveryFileName => (CurrentReportGeneration is { } generation
        ? CaseReportDeliveryNaming.ReportName(
            generation.Snapshot,
            ReportSendHistory.SentCount,
            // The Principal's own name for this report, when it sets one.
            DeliveryRecipientSuggestions?.ReportNames ?? PrincipalReportNames.None,
            DeliveryRecipientSuggestions?.CaseType,
            generation.WorkKind,
            DeliveryRecipientSuggestions?.HasAuditWork ?? false)
        : CaseReportDeliveryNaming.ReportName(
            Case?.Summary.Reference ?? "—",
            Case?.Summary.Registration,
            RecordedOutcome is { } outcome ? CodeWords(outcome) : null,
            ReportSendHistory.SentCount,
            initial: NextReportIsInitial)) + CaseReportDeliveryNaming.Extension;

    /// <summary>
    /// The other work's current report, read once the Case has its Audit: the
    /// send form of either view offers it beside the viewed work's report, so
    /// one email can carry both (operator, 12 October 2026).
    /// </summary>
    public CaseReportGenerationRecord? OtherReportGeneration { get; private set; }

    /// <summary>The other work's sends, which name its report as the send does.</summary>
    public CaseReportSendHistory OtherReportSendHistory { get; private set; } = CaseReportSendHistory.None;

    /// <summary>The primary work's current report on either view of a Case that has its Audit.</summary>
    private CaseReportGenerationRecord? PrimaryReportGeneration =>
        IsPrimaryView ? CurrentReportGeneration : OtherReportGeneration;

    /// <summary>
    /// Whether the other work's report can go in the same send, by the rule
    /// the viewed report's own send follows
    /// (<see cref="CaseReportDeliveryPolicy.IsDeliverable(CaseReportGenerationRecord)"/>).
    /// </summary>
    public bool OtherReportSendable =>
        OtherReportGeneration is { } other && CaseReportDeliveryPolicy.IsDeliverable(other);

    /// <summary>The name the other work's report would be attached under, as the send names it.</summary>
    public string? OtherReportDeliveryFileName => OtherReportGeneration is { } other
        ? CaseReportDeliveryNaming.ReportName(
            other.Snapshot,
            OtherReportSendHistory.SentCount,
            DeliveryRecipientSuggestions?.ReportNames ?? PrincipalReportNames.None,
            DeliveryRecipientSuggestions?.CaseType,
            other.WorkKind,
            DeliveryRecipientSuggestions?.HasAuditWork ?? false) + CaseReportDeliveryNaming.Extension
        : null;

    /// <summary>
    /// Whether the viewed work's report can be sent: its generation is
    /// deliverable, its report stored or storing
    /// (<see cref="CaseReportDeliveryPolicy.IsDeliverable(CaseReportGenerationRecord)"/>).
    /// A delivery may attach a subset of the generation's documents (v28
    /// P22), so this needs no other artifact.
    /// </summary>
    public bool ReportSendable =>
        CurrentReportGeneration is { } generation && CaseReportDeliveryPolicy.IsDeliverable(generation);

    /// <summary>
    /// Whether this page offers Send report: the Report section is in the
    /// viewer's edit session and the report is sendable (v48 items A and H;
    /// operator, 4 November 2026). The section head's Send report, the aside's
    /// Send report step and the dialog itself all read this one answer.
    /// </summary>
    public bool CanSendReport => SectionIsEditable("report") && ReportSendable;

    /// <summary>
    /// The subject the Send report dialog's Subject field starts on (v48 item
    /// C; operator, 4 November 2026): the one the send derives, read from the
    /// same policy, so staff edit what would otherwise be sent. Empty while
    /// the dialog is not offered.
    /// </summary>
    public string ReportDeliverySubject { get; private set; } = string.Empty;

    /// <summary>
    /// Whether this response read what the Send report dialog draws (the
    /// Principal's plan, the senders, the subject and the message): the page
    /// and the section responses do; a commit's answer does not, and the
    /// script keeps the dialog it has across that swap.
    /// </summary>
    public bool ReportDeliveryRead { get; private set; }

    /// <summary>
    /// The Original report card's figures (v48 items I–L; operator,
    /// 4 November 2026): the primary work's report as generated (the
    /// Inspection report, or a standalone Audit Case's first Audit), read from
    /// its newest generation's frozen snapshot on the created Audit's view;
    /// null where the card is not drawn or that report does not exist yet.
    /// </summary>
    public OriginalReportFigures? OriginalReport { get; private set; }

    /// <summary>Whether the aside draws the Original report card: the Audit view once the Audit exists.</summary>
    public bool DrawsOriginalReport => !IsPrimaryView
        && Works is { HasAudit: true }
        // A Garage authorisation and invoice Audit has no original report.
        && CurrentSummary?.AuditWorkflow != AuditWorkflowKind.GarageAuthorisationAndInvoice;

    private void ApplyReportDeliverySubject()
    {
        ReportDeliveryRead = true;
        ReportDeliverySubject = CanSendReport && DeliveryRecipientSuggestions is { } facts
            ? CaseReportDeliveryPolicy.DerivedSubject(ReportSenders.ReplyTo, facts)
            : string.Empty;
    }

    /// <summary>
    /// The card's figures from the Inspection report's snapshot, with the guide
    /// the Engineer's Value came from, as the snapshot froze it. A typed value
    /// names no calculation row and gets no guide. A snapshot frozen before the
    /// guide was kept names it only when it was taken from a single guide;
    /// otherwise the brackets are left off. No read beyond the generation the
    /// page already holds.
    /// </summary>
    private OriginalReportFigures? ReadOriginalReport()
    {
        if (!DrawsOriginalReport || OtherReportGeneration is not { } inspection)
        {
            return null;
        }
        var snapshot = inspection.Snapshot;
        var source = snapshot.AppliedValuationId is null
            ? null
            : snapshot.EngineerValueGuide
                ?? (snapshot.Guides.ValuationGuides.Count == 1 ? snapshot.Guides.ValuationGuides[0] : null);
        var guide = source is { } named ? CaseWorkspaceLabels.Valuation.SourceLabel(named) : null;
        var totalLoss = snapshot.Report.Outcome == AssessmentReportOutcome.TotalLoss;
        return new(
            snapshot.Costs.Printed.Gross,
            totalLoss ? snapshot.Report.SalvageValue : null,
            snapshot.EngineerValue,
            guide,
            // The settlement the Total loss report printed: pre-accident value
            // less salvage.
            totalLoss && snapshot.Report.SalvageValue is not null
                ? snapshot.Report.Presentation().RecommendedSettlement
                : null);
    }

    /// <summary>
    /// The Case report delivery template rendered for this Case, for staff to
    /// review and edit before Send report: what the form's
    /// message box is pre-filled with. Empty while the form is not offered.
    /// What staff submit is sent, not this text.
    /// </summary>
    public string ReportDeliveryMessage { get; private set; } = string.Empty;

    private async Task<string> RenderReportDeliveryMessageAsync(
        ActionActor actor, CancellationToken cancellationToken)
    {
        if (CurrentReportGeneration is not { } generation
            || !CaseReportDeliveryPolicy.IsDeliverable(generation)
            || !SectionIsEditable("report")
            || !StaffAuthorization.IsAuthorized(actor, StaffAccessRight.PerformCasework))
        {
            return string.Empty;
        }

        var facts = new CaseReportDeliveryFacts(
            generation.Snapshot.CaseReference,
            Case?.Summary.Registration,
            RecordedOutcome is { } outcome ? CodeWords(outcome) : null,
            DeliveryRecipientSuggestions?.PrincipalName,
            ReportSendHistory,
            DeliveryDispatchPlan?.Greeting);
        return await renderEmailTemplate.ExecuteAsync(
            actor,
            EmailTemplatePurpose.CaseReportDelivery,
            facts.Values(),
            cancellationToken);
    }

    /// <summary>The recorded outcome code, else null.</summary>
    public string? RecordedOutcome => Assessment?.Field(AssessmentVocabulary.Outcome)?.Value;

    public bool IsTotalLoss => string.Equals(RecordedOutcome, "total_loss", StringComparison.Ordinal);

    public bool IsUnroadworthy => string.Equals(
        Assessment?.Field(AssessmentVocabulary.LegalStatus)?.Value, "unroadworthy", StringComparison.Ordinal);

    /// <summary>The recorded salvage value as a figure, if one is held.</summary>
    public decimal? SalvageValueFigure =>
        decimal.TryParse(Assessment?.Field(AssessmentVocabulary.SalvageValue)?.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;

    /// <summary>
    /// The Current estimate's labour hours (panel and paint), for the figures
    /// strip: the figure the report prints as Labour Hours.
    /// </summary>
    public decimal? LabourHours => CurrentSpecification is { } estimate
        ? ReportRepairCosts.For(estimate).TotalLabourHours
        : null;

    /// <summary>The report's title as the preview card and the draft file name it: "Total Loss Report — MA59BDY".</summary>
    public string ReportTitle
    {
        get
        {
            var outcome = RecordedOutcome;
            var kind = outcome is null
                ? "Assessment"
                : string.Equals(outcome, "total_loss", StringComparison.Ordinal)
                    ? "Total Loss"
                    : CodeWords(outcome);
            return TitleOf(kind, Case?.Summary.Registration);
        }
    }

    private static string TitleOf(string kind, string? registration) =>
        string.IsNullOrWhiteSpace(registration) ? $"{kind} Report" : $"{kind} Report — {registration}";

    public AssessmentReportDraftPreparation? ReportDraftPreparation
    {
        get => reportDraftPreparation;
        private set
        {
            reportDraftPreparation = value;
            reportDraftReasons = null;
        }
    }

    private AssessmentReportDraftPreparation? reportDraftPreparation;

    private IReadOnlyList<AssessmentReadinessItem>? reportDraftReasons;

    /// <summary>
    /// The report's narrative blocks as the Report section offers them (v28
    /// P30), the ones taken off the report among them. Empty while the Case
    /// cannot yet be projected into a report: the readiness rail already
    /// states what is outstanding.
    /// </summary>
    public IReadOnlyList<ReportWordingBlock> ReportWording { get; private set; } = [];

    /// <summary>The addresses the delivery form offers beside its fields (v28 P21).</summary>
    public IReadOnlyList<ReportRecipientCandidate> ReportAddressBook { get; private set; } = [];

    /// <summary>
    /// Who the report leaves as: the Outgoing mailboxes staff choose from,
    /// starting on the default sender.
    /// </summary>
    public CaseMailSenderOptions ReportSenders { get; private set; } = CaseMailSenderOptions.None;

    /// <summary>What the Case's report has already been sent (v28 P23).</summary>
    public CaseReportSendHistory ReportSendHistory { get; private set; } = CaseReportSendHistory.None;

    /// <summary>
    /// What each offered block says when nobody has written their own, so
    /// Recompose puts the composed sentence back without a round trip.
    /// </summary>
    public IReadOnlyDictionary<string, string> ReportWordingComposed { get; private set; } =
        new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>
    /// The heading each offered block carries when the Engineer has not
    /// renamed it. With <see cref="ReportWordingComposed"/> it lets the page
    /// send a block it still shows as drawn as no change, so a section kept
    /// on screen while the Case moved on stores nothing the Engineer did not
    /// write (issue 2042).
    /// </summary>
    public IReadOnlyDictionary<string, string> ReportWordingHeadings { get; private set; } =
        new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>
    /// The accepted statement of truth in its printed parts, from Core, shown
    /// read-only as Report wording's last block in every state the workspace
    /// loads (v45 D, I). Null when the report leaves its statement page out,
    /// or the report inputs cannot be read.
    /// </summary>
    public ReportStatementParts? StatementParts { get; private set; }

    public string? ReportDraftCondition { get; private set; }

    public bool ReportDraftNotReady => ReportDraftPreparation is { CanGenerate: false };

    /// <summary>
    /// The report blockers in the order the page shows what clears them,
    /// ordered once per preparation.
    /// </summary>
    public IReadOnlyList<AssessmentReadinessItem> ReportDraftReasons =>
        reportDraftReasons ??=
            Pegasus.Web.Presentation.CaseWorkspaceLabels.Report.InPageOrder(ReportDraftPreparation?.Reasons ?? []);

    /// <summary>
    /// The Case's current generated report snapshot (B05): the newest
    /// generation that no later material change has superseded, with every
    /// artifact it was asked for. Null until the first generation.
    /// </summary>
    public CaseReportGenerationRecord? CurrentReportGeneration { get; private set; }

    public IReadOnlyList<RetainedApprovedMailboxReportSentEvidence> ReportSentEvidenceMatches { get; private set; } = [];

    private const string OpenReportKey = "CaseOpenReport";

    /// <summary>
    /// The report Generate report has just recorded or stored, carried to the
    /// one page that follows so that page opens it in the viewer. Null on every
    /// later read of the Case.
    /// </summary>
    public Guid? OpenReportArtifactId => TempData[OpenReportKey] switch
    {
        // TempData materializes Guid-shaped strings as Guid values.
        Guid artifactId => artifactId,
        string text when Guid.TryParse(text, out var artifactId) => artifactId,
        _ => null,
    };

    /// <summary>The dispatch facts of the shown generation: the Principal's rules read with the Case.</summary>
    public ReportDispatchFacts? DeliveryRecipientSuggestions { get; private set; }

    /// <summary>
    /// The one plan the delivery form follows, made once when the page loads
    /// with no answers; Send report plans again with staff's answers.
    /// </summary>
    public ReportDispatchPlan? DeliveryDispatchPlan { get; private set; }

    public string GenerateReportOperationKey { get; private set; } = NewOperationKey();

    public string GenerateFeeNoteOperationKey { get; private set; } = NewOperationKey();

    public string GeneratePrincipalInvoiceOperationKey { get; private set; } = NewOperationKey();

    public string GenerateRepairSpecOperationKey { get; private set; } = NewOperationKey();

    public string GenerateImagePackOperationKey { get; private set; } = NewOperationKey();

    public string SendReportOperationKey { get; private set; } = NewOperationKey();

    /// <summary>
    /// The report's wording blocks for a Case whose report can be projected:
    /// the snapshot the blocks compose from, and every block the section
    /// offers. A Case that cannot yet be projected has neither.
    /// </summary>
    private (AssessmentReportSnapshot? Snapshot, IReadOnlyList<ReportWordingBlock> Offered) WordingOf(
        AssessmentReportProjectionInput projection) =>
        Pegasus.Web.Presentation.ReportWordingEdits.Offered(projection, clock.GetUtcNow());

    /// <summary>
    /// The working preview, exactly as the report would be generated: the
    /// report followed by its fee note.
    /// </summary>
    public Task<IActionResult> OnGetPreviewReportDraftAsync(
        Guid id,
        CancellationToken cancellationToken) =>
        PreviewReportDraftAsync(id, CaseReportArtifactKind.AssessmentReport, cancellationToken);

    /// <summary>
    /// The included images as they would print (v28 P42): the same working
    /// snapshot the report preview renders, as the image pack alone. Nothing
    /// is persisted; a Case with no image in the report has none to show.
    /// </summary>
    public Task<IActionResult> OnGetPreviewImagePackAsync(
        Guid id,
        CancellationToken cancellationToken) =>
        PreviewReportDraftAsync(id, CaseReportArtifactKind.ImagePack, cancellationToken);

    private async Task<IActionResult> PreviewReportDraftAsync(
        Guid id,
        CaseReportArtifactKind kind,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        GenerateCaseAssessmentReportDraftResult result;
        try
        {
            result = await HttpContext.RequestServices
                .GetRequiredService<GenerateCaseAssessmentReportDraft>()
                .ExecuteAsync(id, actor, kind, cancellationToken);
        }
        catch (ReportRenderRejectedException exception)
        {
            LogCaseCommandFailed(logger, id, "preview_report", exception);
            // An image pack of a Case whose report uses no image is refused
            // rather than rendered empty.
            return Request.Headers.ContainsKey("X-Pegasus-Document-Preview")
                ? EnhancedPreviewRefusal(exception.Message)
                : RedirectToReport(id);
        }
        switch (result.Outcome)
        {
            case GenerateCaseAssessmentReportDraftOutcome.NotFound:
                return NotFound();
            case GenerateCaseAssessmentReportDraftOutcome.NotReady:
                var detail = "The report draft is not ready. " + string.Join(
                    " ",
                    result.Reasons.Select(reason =>
                        $"{reason.Requirement}: {reason.WhyOutstanding}"));
                if (Request.Headers.ContainsKey("X-Pegasus-Document-Preview"))
                {
                    return EnhancedPreviewRefusal(detail);
                }
                // The Report section lists each blocker with its section.
                return RedirectToReport(id);
            default:
                // DOCS-014: an inline preview of the unretained working
                // draft is a view, never a completed download — recorded
                // only once the draft actually rendered, at most once per
                // Case, artifact kind, staff member and day.
                await reportGenerations.RecordDraftPreviewedAsync(
                    new(actor, id, kind, DateTimeOffset.UtcNow),
                    cancellationToken);
                return File(result.Draft!.Pdf, "application/pdf");
        }
    }

    /// <summary>
    /// B05's immutable generation: freezes the accepted snapshot inside the
    /// store's short transaction and renders through the registered
    /// renderer, one artifact per request. The draft handlers above stay for
    /// the labelled ungenerated working preview; this is the real report.
    /// The report always ends with its fee note, and the same button makes
    /// the separate fee note from the same frozen snapshot (operator, 7
    /// October 2026), the Principal's own invoice for a Principal whose
    /// setting asks for one, and each companion document the Principal's
    /// rules require, so Send report has them. They are made together with
    /// the report from the one frozen generation, and each stands or fails on
    /// its own (operator, 18 December 2026).
    /// </summary>
    public Task<IActionResult> OnPostGenerateReportAsync(
        Guid id,
        string operationKey,
        string feeNoteOperationKey,
        string? principalInvoiceOperationKey,
        string? imagePackOperationKey,
        string? repairSpecOperationKey,
        string? editLeaseToken,
        long expectedCaseVersion,
        CancellationToken cancellationToken) =>
        GenerateArtifactAsync(
            id, operationKey, editLeaseToken, expectedCaseVersion,
            CaseReportArtifactKind.AssessmentReport,
            targetGenerationId: null, cancellationToken,
            new(
                feeNoteOperationKey,
                principalInvoiceOperationKey,
                // A form without the keys of both required companions makes neither.
                string.IsNullOrEmpty(imagePackOperationKey) || string.IsNullOrEmpty(repairSpecOperationKey)
                    ? null
                    : imagePackOperationKey,
                string.IsNullOrEmpty(imagePackOperationKey) || string.IsNullOrEmpty(repairSpecOperationKey)
                    ? null
                    : repairSpecOperationKey));

    /// <summary>
    /// The two companion documents a delivery may attach (v28 P22). Each is a
    /// separate artifact of the generation that is already confirmed, so it
    /// carries that generation's own facts: the Repair Spec is the estimate
    /// the generation pinned, the images are the ones its report prints.
    /// </summary>
    public Task<IActionResult> OnPostGenerateRepairSpecAsync(
        Guid id,
        string operationKey,
        string? editLeaseToken,
        long expectedCaseVersion,
        Guid targetGenerationId,
        CancellationToken cancellationToken) =>
        GenerateArtifactAsync(
            id, operationKey, editLeaseToken, expectedCaseVersion,
            CaseReportArtifactKind.RepairSpecification,
            targetGenerationId, cancellationToken);

    public Task<IActionResult> OnPostGenerateImagePackAsync(
        Guid id,
        string operationKey,
        string? editLeaseToken,
        long expectedCaseVersion,
        Guid targetGenerationId,
        CancellationToken cancellationToken) =>
        GenerateArtifactAsync(
            id, operationKey, editLeaseToken, expectedCaseVersion,
            CaseReportArtifactKind.ImagePack,
            targetGenerationId, cancellationToken);

    /// <summary>
    /// Every Generate, in or out of edit mode: the report (operator, 26
    /// September 2026) and its companion documents (issue 912, 28 September
    /// 2026). Without a lease the handler claims one for the generation.
    /// Posted from the Inspection view, it makes the Inspection report of a
    /// Case that has its Audit (operator, 1 October 2026). The documents made
    /// with the report run under the same lease.
    /// </summary>
    private async Task<IActionResult> GenerateArtifactAsync(
        Guid id,
        string operationKey,
        string? editLeaseToken,
        long expectedCaseVersion,
        CaseReportArtifactKind kind,
        Guid? targetGenerationId,
        CancellationToken cancellationToken,
        CaseReportCompanionKeys? companionKeys = null)
    {
        var keys = companionKeys ?? CaseReportCompanionKeys.None;
        if (string.IsNullOrWhiteSpace(editLeaseToken))
        {
            return await GenerateWithOneOffLeaseAsync(
                id, operationKey, expectedCaseVersion, kind,
                targetGenerationId, keys, cancellationToken);
        }
        var guard = await GuardReportCommandAsync(id, operationKey, editLeaseToken, cancellationToken);
        if (guard is not null)
        {
            return guard;
        }
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }
        return await GenerateAsync(
            actor, id, operationKey, editLeaseToken, expectedCaseVersion,
            kind, targetGenerationId, keys, cancellationToken);
    }

    /// <summary>
    /// A Generate outside edit mode: the handler claims the Case's edit lease
    /// for this one generation and releases it after, the way Work Centre
    /// actions do. A colleague's live lease refuses the claim with the
    /// claim's own wording. A generation never consumes the lease, so the
    /// release runs whatever the outcome.
    /// </summary>
    private async Task<IActionResult> GenerateWithOneOffLeaseAsync(
        Guid id,
        string operationKey,
        long expectedCaseVersion,
        CaseReportArtifactKind kind,
        Guid? targetGenerationId,
        CaseReportCompanionKeys keys,
        CancellationToken cancellationToken)
    {
        var guard = await GuardSectionCommandAsync(
            id, operationKey, editLeaseToken: null, () => RedirectToReport(id), cancellationToken,
            requireLease: false);
        if (guard is not null)
        {
            return guard;
        }
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        OneCommandEditClaim lease;
        try
        {
            lease = await OneCommandEdit.ClaimAsync(
                id, isTriageCase: false, expectedCaseVersion, actor, NewOperationKey(), cancellationToken);
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogCaseCommandFailed(logger, id, "claim_lease", exception);
            TempData["CaseError"] = ClaimLeaseFailureMessage(exception);
            return RedirectToReport(id);
        }

        return await OneCommandEdit.RunClaimedAsync(lease, actor, () => GenerateAsync(
            actor, id, operationKey, lease.Token, expectedCaseVersion,
            kind, targetGenerationId, keys, cancellationToken));
    }

    /// <summary>
    /// The generation itself, once guarded. A report request is one press of
    /// Generate report (<see cref="CaseReportActs.GenerateReportAsync"/>): the
    /// report, its separate fee note (operator, 7 October 2026), the
    /// Principal's own invoice and each companion document the Principal's
    /// rules require, made together from the one frozen generation, each
    /// standing or failing on its own. Any other kind is the one document.
    /// </summary>
    private async Task<IActionResult> GenerateAsync(
        ActionActor actor,
        Guid id,
        string operationKey,
        string editLeaseToken,
        long expectedCaseVersion,
        CaseReportArtifactKind kind,
        Guid? targetGenerationId,
        CaseReportCompanionKeys keys,
        CancellationToken cancellationToken)
    {
        var request = CaseReportActs.RequestFor(
            actor, id, expectedCaseVersion, editLeaseToken, operationKey, kind, targetGenerationId, WorkSelector);
        if (kind == CaseReportArtifactKind.AssessmentReport)
        {
            var reportActs = HttpContext.RequestServices.GetRequiredService<CaseReportActs>();
            var documents = await reportActs.GenerateReportAsync(request, keys, cancellationToken);
            return PresentPress(id, documents);
        }

        // One custody batch around the document's filing, as for a press.
        var generator = HttpContext.RequestServices.GetRequiredService<IGenerateCaseReport>();
        await using var batch = generator.BeginBatch();
        CaseReportPressDocument document;
        try
        {
            document = new(request, await generator.ExecuteAsync(request, cancellationToken), null);
        }
        catch (Exception exception) when (exception is StaffAuthorizationException || IsGenerationFailure(exception))
        {
            document = new(request, null, exception);
        }
        return Present(document, followOn: false) ?? RedirectToReport(id);
    }

    /// <summary>
    /// How a press of Generate report reads back. A refusal of authority ends
    /// the request as forbidden, and a fault that is not a generation failure
    /// goes on as it is, as each did for the one document it came from. A
    /// document not found ends the request too. Otherwise each document says
    /// its own outcome: the documents made with the report first, in the order
    /// they were made, and the report last, so its own message is the one a
    /// failure of both leaves. A companion's outcome leaves the report's
    /// standing.
    /// </summary>
    private IActionResult PresentPress(Guid id, IReadOnlyList<CaseReportPressDocument> documents)
    {
        foreach (var document in documents)
        {
            if (document.Failure is StaffAuthorizationException)
            {
                return Forbid();
            }
            if (document.Failure is { } failure && !IsGenerationFailure(failure))
            {
                ExceptionDispatchInfo.Throw(failure);
            }
        }
        for (var index = 1; index < documents.Count; index++)
        {
            if (Present(documents[index], followOn: true) is NotFoundResult notFound)
            {
                return notFound;
            }
        }
        if (documents.Count > 0 && Present(documents[0], followOn: false) is NotFoundResult reportNotFound)
        {
            return reportNotFound;
        }
        return RedirectToReport(id);
    }

    /// <summary>
    /// How one document's generation reads back. A generated document, or one
    /// recorded on its way to Box, answers no action; every other outcome
    /// answers the action that ends the
    /// request. One made with its report (<paramref name="followOn"/>) leaves
    /// the report's confirmation standing.
    /// </summary>
    private IActionResult? Present(CaseReportPressDocument document, bool followOn)
    {
        var id = document.Request.CaseId;
        var kind = document.Request.Kind;
        if (document.Failure is StaffAuthorizationException)
        {
            return Forbid();
        }
        if (document.Failure is { } exception)
        {
            LogCaseCommandFailed(logger, id, "generate_report", exception);
            TempData["CaseError"] = ReportGenerationFailureMessage(kind, exception);
            return RedirectToReport(id);
        }

        var result = document.Result
            ?? throw new InvalidOperationException("A generated document answers its result.");
        if (PresentReportGenerationFailure(kind, result.Outcome, result.Reasons, IsRecorded(kind, result.Generation)))
            return RedirectToReport(id);
        switch (result.Outcome)
        {
            case CaseReportGenerationOutcome.NotFound:
                return NotFound();
            default:
                // Generated, or recorded on its way to Box: a recorded document
                // is presented as a stored one is (operator, 19 December 2026:
                // "Yes, as before"); only its filing reads Storing.
                ClearLeaseState();
                MarkReportToOpen(kind, result.Generation);
                // The fee note, the Principal's own invoice and the companions
                // made with their report leave its confirmation standing.
                if (!followOn && kind is not (CaseReportArtifactKind.FeeNote or CaseReportArtifactKind.PrincipalInvoice))
                {
                    TempData["CaseStatus"] = kind switch
                    {
                        CaseReportArtifactKind.AssessmentReport =>
                            Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.ReportGenerated,
                        CaseReportArtifactKind.RepairSpecification =>
                            Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.RepairSpecGenerated,
                        _ => Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.ImagesGenerated,
                    };
                }
                return null;
        }
    }

    /// <summary>
    /// The faults a generation tells staff about: a refusal, a file that could
    /// not be read or stored, and a generation that ran out of time. A request
    /// the browser abandoned is none of them, and goes on as cancelled.
    /// </summary>
    private bool IsGenerationFailure(Exception exception) => exception switch
    {
        OperationCanceledException => !HttpContext.RequestAborted.IsCancellationRequested,
        ArgumentException
            or InvalidOperationException
            or IOException
            or InvalidDataException
            or TimeoutException
            or HttpRequestException
            or ReportRenderRejectedException => true,
        _ => false,
    };

    private static string ReportGenerationFailureMessage(CaseReportArtifactKind kind, Exception exception) => exception switch
    {
        ReportRenderRejectedException => exception.Message,
        OperationCanceledException or TimeoutException => CaseWorkspaceLabels.ReportDelivery.TookTooLong(kind),
        HttpRequestException or IOException => CaseWorkspaceLabels.ReportDelivery.NotStoredInBox(kind),
        _ => MutationRefusalMessage(exception, NotGenerated(kind)),
    };

    private bool PresentReportGenerationFailure(CaseReportArtifactKind kind, CaseReportGenerationOutcome? outcome,
        IReadOnlyList<AssessmentReadinessItem> reasons, bool recorded)
    {
        if (outcome == CaseReportGenerationOutcome.NotReady)
            TempData["CaseError"] = string.Join(" ", CaseWorkspaceLabels.ReportDelivery.GenerationNotReady + ":",
                string.Join("; ", reasons.Select(reason => $"{reason.Requirement}: {reason.WhyOutstanding}")));
        else if (outcome == CaseReportGenerationOutcome.Pending && !recorded)
            TempData["CaseWarning"] = CaseWorkspaceLabels.ReportDelivery.GenerationPending;
        else if (outcome == CaseReportGenerationOutcome.Failed)
            TempData["CaseError"] = NotGenerated(kind);
        else return false;
        return true;
    }

    /// <summary>The document that was not generated, named as staff know it.</summary>
    private static string NotGenerated(CaseReportArtifactKind kind) => kind switch
    {
        CaseReportArtifactKind.AssessmentReport =>
            Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.ReportNotGenerated,
        CaseReportArtifactKind.FeeNote =>
            Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.FeeNoteNotGenerated,
        CaseReportArtifactKind.RepairSpecification =>
            Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.RepairSpecNotGenerated,
        CaseReportArtifactKind.PrincipalInvoice =>
            Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.PrincipalInvoiceNotGenerated,
        _ => Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.ImagesNotGenerated,
    };

    private void MarkReportToOpen(CaseReportArtifactKind kind, CaseReportGenerationRecord? generation)
    {
        if (kind == CaseReportArtifactKind.AssessmentReport
            && generation?.Artifacts.FirstOrDefault(artifact =>
                artifact.Kind == CaseReportArtifactKind.AssessmentReport
                && CanOpenReportArtifact(artifact)) is { } openable)
        {
            TempData[OpenReportKey] = openable.Id.ToString("D");
        }
    }

    /// <summary>
    /// Whether the press's document of <paramref name="kind"/> is recorded:
    /// stored, or on its way to Box with its version and hash
    /// (<see cref="CaseReportDeliveryPolicy.IsDeliverable(CaseReportArtifactRecord)"/>).
    /// </summary>
    private static bool IsRecorded(CaseReportArtifactKind kind, CaseReportGenerationRecord? generation) =>
        generation?.Artifacts.FirstOrDefault(artifact => artifact.Kind == kind) is { } artifact
        && CaseReportDeliveryPolicy.IsDeliverable(artifact);

    /// <summary>
    /// Whether a generated artifact has a recorded file that can be opened:
    /// confirmed in Box, or pending settlement with a recorded version (read
    /// from Pegasus's recovery copy while filing is pending, or from Box once
    /// custody confirms it).
    /// </summary>
    public static bool CanOpenReportArtifact(CaseReportArtifactRecord? artifact) =>
        artifact is { Filing: CaseReportArtifactFiling.Stored or CaseReportArtifactFiling.BeingStored };

    /// <summary>
    /// Reopens a generated artifact's immutable bytes — confirmed in Box or
    /// pending Box filing from its verified recovery copy — never a
    /// regeneration and never an unrecorded, Failed or Unknown artifact (the
    /// store refuses those; the page does not decide).
    /// </summary>
    public async Task<IActionResult> OnGetGeneratedArtifactAsync(
        Guid id,
        Guid generationId,
        Guid artifactId,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }
        if (!await HasAssessmentAccessAsync(id, actor, cancellationToken))
        {
            return NotFound();
        }

        Pegasus.Core.Documents.LogicalDocumentContent content;
        try
        {
            content = await generatedArtifacts.OpenAsync(
                actor, id, generationId, artifactId, cancellationToken);
        }
        catch (Pegasus.Core.Documents.RetainedVersionUnavailableException exception)
        {
            LogCaseCommandFailed(logger, id, "open_generated_artifact", exception);
            return Pegasus.Web.Pages.Cases.Documents.DownloadModel.RetainedVersionUnavailable(
                Request, Response, exception);
        }
        // The file result owns and disposes the stream once the body is
        // written; disposing here would close it before MVC reads it.
        return File(content.Content, content.MediaType, content.FileName);
    }

    /// <summary>
    /// Prints the garage figures of the generation the report card shows, as
    /// an unretained document: nothing is filed and no lease is taken.
    /// </summary>
    public async Task<IActionResult> OnGetGarageFiguresAsync(
        Guid id,
        Guid generationId,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }
        if (!await HasAssessmentAccessAsync(id, actor, cancellationToken))
        {
            return NotFound();
        }

        PrintedGarageFigures? printed;
        try
        {
            printed = await HttpContext.RequestServices.GetRequiredService<PrintGarageFigures>()
                .ExecuteAsync(id, WorkSelector, generationId, actor, cancellationToken);
        }
        catch (Exception exception) when (exception is ReportRenderRejectedException or TimeoutException)
        {
            LogCaseCommandFailed(logger, id, "print_garage_figures", exception);
            if (Request.Headers.ContainsKey("X-Pegasus-Document-Preview"))
            {
                return EnhancedPreviewRefusal(GarageFiguresSnapshot.NotGenerated);
            }
            TempData["CaseError"] = GarageFiguresSnapshot.NotGenerated;
            return RedirectToReport(id);
        }
        if (printed is null)
        {
            return NotFound();
        }

        await estimateDocumentPresentations.RecordPreviewedAsync(
            new(actor, id, printed.EstimateId, printed.EstimateVersion, DateTimeOffset.UtcNow) { GarageFigures = true },
            cancellationToken);
        Response.Headers.ContentDisposition =
            new ContentDispositionHeaderValue("inline") { FileName = printed.Artifact.SuggestedFileName }.ToString();
        return File(printed.Artifact.Pdf, "application/pdf");
    }

    /// <summary>
    /// Sends the current generation's report in one step (operator, 6 October
    /// 2026): the staff-reviewed recipients, the documents chosen and the
    /// message submitted go to A's staff send transport under this form's
    /// operation key, so a repeated submission of one form replays one send.
    /// The send boundary re-checks the generation and the attachment hashes.
    /// A's returned state is mapped truthfully: only observation says sent,
    /// and an Unknown outcome never claims one.
    /// </summary>
    public async Task<IActionResult> OnPostSendReportAsync(
        Guid id,
        string operationKey,
        string? editLeaseToken,
        long expectedCaseVersion,
        Guid generationId,
        long expectedGenerationVersion,
        string? coveringMessage,
        string[]? toRecipients,
        string[]? ccRecipients,
        CaseReportArtifactKind[]? attach,
        Guid? fromMailboxId,
        Guid? secondGenerationId,
        long? secondExpectedGenerationVersion,
        CaseReportArtifactKind[]? secondAttach,
        string? dispatchFingerprint,
        string? stopOverrideReason,
        string[]? holdsDone,
        string? subject,
        bool deleteCaseCorrespondence,
        Guid[]? offeredFile,
        CancellationToken cancellationToken)
    {
        var guard = await GuardReportCommandAsync(id, operationKey, editLeaseToken, cancellationToken);
        if (guard is not null)
        {
            return guard;
        }
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        try
        {
            CaseReportDeliveryPolicy.CoveringMessage(coveringMessage);
        }
        catch (ArgumentException)
        {
            TempData["CaseError"] = Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.MessageRefused;
            return RedirectToReport(id, reopenSend: true);
        }

        // The other work's documents go only with its report (operator, 13
        // December 2026): a post naming one without it, or its report without
        // the version the form showed, is refused, never sent short. The
        // version alone is every form's that offers that report.
        if (secondGenerationId is null
            ? secondAttach is { Length: > 0 }
            : secondExpectedGenerationVersion is null)
        {
            TempData["CaseError"] = StaffMailAttachmentResolver.SelectionChanged;
            return RedirectToReport(id, reopenSend: true);
        }

        StaffMailOperation operation;
        try
        {
            var command = new SendCaseReportRequest(
                actor,
                id,
                expectedCaseVersion,
                editLeaseToken!,
                generationId,
                expectedGenerationVersion,
                operationKey,
                coveringMessage!,
                new(toRecipients ?? [], ccRecipients ?? []),
                attach,
                WorkSelector,
                fromMailboxId,
                // The other work's report, when its tick is on: always
                // its report, with the documents of it ticked.
                secondGenerationId is { } secondId && secondExpectedGenerationVersion is { } secondVersion
                    ? new(secondId, secondVersion,
                        [CaseReportArtifactKind.AssessmentReport, .. (secondAttach ?? [])],
                        PostedAttachmentNames("secondFileName"))
                    : null,
                DispatchFingerprint: dispatchFingerprint,
                AcknowledgedHolds: holdsDone ?? [],
                StopOverrideReason: stopOverrideReason,
                // The subject and the documents' names as staff left them
                // in the composer (v48 items C and E).
                Subject: subject,
                AttachmentNames: PostedAttachmentNames("fileName"),
                // The dialog's Delete case correspondence tick.
                TidiesCaseCorrespondence: deleteCaseCorrespondence,
                // The offered Case files staff ticked, and the
                // names staff gave the Case's files.
                OfferedFileIds: offeredFile ?? [],
                CaseFileNames: PostedCaseFileNames());
            if (MailTiming.Requested(Request, out var time))
            {
                var prepared = await PostService<SendCaseReport>().PrepareAsync(command, cancellationToken);
                await PostService<ScheduleMail>().BookReportAsync(prepared, expectedCaseVersion, time, cancellationToken);
                TempData["CaseStatus"] = "E-mail scheduled.";
                return RedirectToPage("/Cases/Details", null, new { id, section = "files" }, "case-files-correspondence");
            }
            operation = await sendCaseReport.ExecuteAsync(command, cancellationToken);
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
        catch (StaffMailOutcomeUnknownException exception)
        {
            // Recorded Unknown: shown as a returned Unknown is.
            Pegasus.Web.Pages.Mail.StaffMailSendLog.OutcomeUnknown(
                logger, exception.Operation.Id, exception.Operation.ApprovedMailboxId, exception);
            operation = exception.Operation;
        }
        catch (Exception exception) when (exception is ArgumentException
            or InvalidOperationException
            or KeyNotFoundException)
        {
            TempData["CaseError"] = exception is ArgumentException && Request.Form["sendTiming"] == "later"
                ? RefusalText.WithoutParameterTail(exception)
                : MutationRefusalMessage(exception, "The report was not sent. Retry the operation.");
            return RedirectToReport(id, reopenSend: true);
        }

        ClearLeaseState();
        switch (operation.State)
        {
            case StaffMailState.Sent:
                TempData["CaseStatus"] =
                    Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.SendObservedSent;
                break;
            case StaffMailState.Submitted:
                TempData["CaseStatus"] =
                    Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.SendAccepted;
                break;
            case StaffMailState.Failed:
                // A refusal the Mail pages have their own sentence for reads
                // the same here; any other failure keeps the report's words.
                TempData["CaseError"] = operation.FailureCode switch
                {
                    { } refused when refused is "staff_send_content_invalid" or "staff_send_authorization_lost"
                        || refused.StartsWith("graph_rejected_", StringComparison.Ordinal)
                        => Pegasus.Web.Presentation.OperatorLabels.StaffMail.Failure(refused),
                    var other => Pegasus.Web.Presentation.OperatorLabels.StaffMail.RetainedVersionFailure(other)
                        ?? Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.SendFailed
                };
                break;
            case StaffMailState.Unknown:
                TempData["CaseError"] =
                    Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.SendUnknown;
                break;
            case StaffMailState.Cancelled:
                TempData["CaseStatus"] =
                    Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.SendCancelled;
                break;
            default:
                // Prepared/DraftCreating/DraftReady/Sending: the transport
                // accepted work that is still in flight — neither success
                // nor failure is claimed.
                TempData["CaseStatus"] =
                    Pegasus.Web.Presentation.CaseWorkspaceLabels.ReportDelivery.SendInProgress;
                break;
        }

        return RedirectToReport(id);
    }

    /// <summary>
    /// The Report-section mutation guard: the estimate guard's rules
    /// (writable case, valid form and live lease) with the Report
    /// section's redirect target. The command store compares the posted Case
    /// version with current persisted state.
    /// </summary>
    private Task<IActionResult?> GuardReportCommandAsync(
        Guid id,
        string operationKey,
        string? editLeaseToken,
        CancellationToken cancellationToken) =>
        GuardSectionCommandAsync(
            id,
            operationKey,
            editLeaseToken,
            () => RedirectToReport(id),
            cancellationToken);

    /// <summary>
    /// Back to the Report section, in the view the request came from; a
    /// refused send reopens the Send report dialog on its notice (v48 item N).
    /// </summary>
    private RedirectToPageResult RedirectToReport(Guid id, bool reopenSend = false) =>
        RedirectToPage("/Cases/Details", new { id, section = "report", view = ReturnView, dialog = reopenSend ? "send-report" : null });

    /// <summary>
    /// The names staff gave the send's documents (v48 item E): one hidden
    /// <c>{prefix}-{kind}</c> field per Files row, empty while the row keeps
    /// its policy name. Null when no row was renamed.
    /// </summary>
    private Dictionary<CaseReportArtifactKind, string>? PostedAttachmentNames(string prefix)
    {
        Dictionary<CaseReportArtifactKind, string>? names = null;
        foreach (var key in Request.Form.Keys)
        {
            var parts = key.Split('-');
            if (parts.Length == 2
                && parts[0] == prefix
                && Enum.TryParse<CaseReportArtifactKind>(parts[1], ignoreCase: false, out var kind)
                && Request.Form[key].ToString() is { Length: > 0 } name
                && !string.IsNullOrWhiteSpace(name))
            {
                (names ??= [])[kind] = name;
            }
        }
        return names;
    }

    /// <summary>
    /// The names staff gave the Case's files in the composer, one
    /// <c>caseFileName-{occurrence}</c> field per filed estimate or offered
    /// file row; a row left on its filed name posts nothing.
    /// </summary>
    private Dictionary<Guid, string>? PostedCaseFileNames()
    {
        Dictionary<Guid, string>? names = null;
        foreach (var key in Request.Form.Keys)
        {
            if (key.StartsWith(CaseFileNameField, StringComparison.Ordinal)
                && Guid.TryParseExact(key[CaseFileNameField.Length..], "N", out var occurrenceId)
                && Request.Form[key].ToString() is { } name
                && !string.IsNullOrWhiteSpace(name))
            {
                (names ??= [])[occurrenceId] = name;
            }
        }
        return names;
    }

    /// <summary>The prefix of a Case file row's name field in the Send report dialog.</summary>
    public const string CaseFileNameField = "caseFileName-";
}

/// <summary>
/// The Original report card (v48): the Inspection report's printed repair
/// cost, its salvage value when that report was a Total loss, the
/// Engineer's Value it printed with the guide its basis card came from, and
/// the settlement a Total loss report printed.
/// </summary>
public sealed record OriginalReportFigures(
    decimal RepairCostIncVat,
    decimal? SalvageValue,
    decimal EngineerValue,
    string? Guide,
    decimal? Settlement);
