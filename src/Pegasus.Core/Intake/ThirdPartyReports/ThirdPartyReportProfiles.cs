using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Pegasus.Core.Intake.ThirdPartyReports;

/// <summary>
/// The third-party engineer report families the reference corpus proves. A
/// family is an issuer's report layout, never a folder or a file name: the
/// selector reads the document's own printed identity and report role.
/// </summary>
public enum ThirdPartyReportFamily
{
    Connexus,
    ExclusiveErehr,
    EvaBodyshop,
    Laird,
    Montgomery,
    SPrint,
    JohnRBell,
    Audaglass
}

/// <summary>
/// What a source document is. Only <see cref="EngineerReport"/> yields a
/// report candidate; every other role is routed to its own existing owner and
/// deliberately produces no report verdict.
/// </summary>
public enum ThirdPartyDocumentRole
{
    EngineerReport,
    Estimate,
    VehicleHistory,
    Invoice,
    ImageEvidence,

    /// <summary>
    /// A capture service's PDF (Tractable): a document type,
    /// not a Principal or an issuer. Its vehicle identity is read and its
    /// photographs are kept; it yields no report verdict.
    /// </summary>
    VehicleCapture
}

/// <summary>Exactly one of three outcomes; there is no confidence score.</summary>
public enum ThirdPartySelectionOutcome
{
    Selected,
    NotApplicable,
    Ambiguous
}

public enum ThirdPartySelectionReason
{
    /// <summary>One report signature matched: <c>Family</c> carries it.</summary>
    DocumentSignatureMatched,

    /// <summary>The document carries readable text but no known signature.</summary>
    NoDocumentSignature,

    /// <summary>One signature matched and it is an explicit non-report role.</summary>
    NonReportDocumentRole,

    /// <summary>
    /// The source yielded no readable text at all (a scan-only PDF). No family
    /// and no document role can be read without OCR, and neither is guessed
    /// from the file name — the fields stay unavailable rather than invented.
    /// </summary>
    TextUnavailableRequiresOcr,

    /// <summary>More than one signature matched; every match is reported.</summary>
    MultipleDocumentSignatures
}

/// <summary>
/// Immutable identity of the source being read: the retained bytes' hash and
/// occurrence plus whichever logical document handles the caller already holds.
/// </summary>
/// <param name="SourceLabel">
/// The retained source's own name, used as the document-level locator for a row
/// that has no page of its own to point at — a verdict about a document whose
/// text could not be read has no page, and a persisted row that names no part of
/// the document it is about is exactly what this slice's locator invariant
/// forbids (C05-R-16).
///
/// It is a locator and never evidence: nothing here matches a signature, a
/// family or a field value against it, so the issuer is still read from the
/// document's own printed text and never inferred from the file name.
/// </param>
public sealed record ThirdPartyReportSourceContext(
    Guid ReceiptId,
    string Sha256,
    int Occurrence,
    Guid? DocumentId = null,
    Guid? DocumentVersionId = null,
    Guid? IntakeAssetId = null,
    string ReaderVersion = "unspecified_reader",
    string SourceLabel = "");

/// <summary>
/// A finite, versioned document signature: required text signals that must all
/// appear, and negative signals none of which may. No priority, no ordering, no
/// first-match — every signature is evaluated and the outcome is the count.
/// </summary>
public sealed record ThirdPartyDocumentSignature(
    string Key,
    string Version,
    string? Issuer,
    ThirdPartyReportFamily? Family,
    ThirdPartyDocumentRole Role,
    string IssuerPattern,
    IReadOnlyList<string> Required,
    IReadOnlyList<string> Negative,
    IReadOnlyList<string>? RequiredHeadings = null,
    IReadOnlyList<string>? NegativeHeadings = null);

/// <summary>One signature that matched, with the page its issuer evidence sits on.</summary>
public sealed record ThirdPartyDocumentSignatureMatch(
    string SignatureKey,
    string? Issuer,
    ThirdPartyReportFamily? Family,
    ThirdPartyDocumentRole Role,
    int? Page,
    string SourceLabel,
    string Evidence);

/// <summary>
/// The selection verdict. <see cref="Issuer"/> is always present so the source
/// row records the outcome even when nothing was proved: Usable for a selected
/// family, Ambiguous when several signatures matched, Missing otherwise.
/// </summary>
public sealed record ThirdPartyReportSelection(
    ThirdPartySelectionOutcome Outcome,
    ThirdPartySelectionReason Reason,
    ThirdPartyReportFamily? Family,
    ThirdPartyDocumentRole? DocumentRole,
    SourceFieldCandidate Issuer,
    IReadOnlyList<ThirdPartyDocumentSignatureMatch> Matches);

/// <summary>
/// One page of readable source text, with the page number read from the
/// reader's fragment label (<c>"…, page 3"</c>) — the only place a page number
/// exists on <see cref="IntakeContentFragment"/>.
/// </summary>
internal sealed record ThirdPartySourcePage(
    int? Page,
    string SourceLabel,
    string Text,
    string Flat)
{
    private static readonly Regex PageLabel = new(
        @",\s*page\s+(?<n>\d+)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    private static readonly Regex Whitespace = new(
        @"\s+",
        RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    public static IReadOnlyList<ThirdPartySourcePage> Read(IntakeSourceReadResult readResult)
    {
        var pages = new List<ThirdPartySourcePage>();
        foreach (var fragment in readResult.Content)
        {
            if (string.IsNullOrWhiteSpace(fragment.Text))
            {
                continue;
            }

            var text = Normalize(fragment.Text);
            var label = fragment.SourceLabel ?? string.Empty;
            var match = PageLabel.Match(label);
            var page = match.Success
                ? int.Parse(match.Groups["n"].ValueSpan, provider: CultureInfo.InvariantCulture)
                : (int?)null;
            pages.Add(new(page, label, text, Whitespace.Replace(text, " ")));
        }

        return pages;
    }

    /// <summary>
    /// One document's text as the signatures read it: the same normalisation
    /// and whitespace folding a page's <see cref="Flat"/> carries.
    /// </summary>
    internal static string Flatten(string text) => Whitespace.Replace(Normalize(text), " ");

    /// <summary>
    /// One document's text with the same normalisation and its line breaks
    /// kept, so a required heading is matched as the line it prints on.
    /// </summary>
    internal static string NormalizeLines(string text) => Normalize(text);

    private static string Normalize(string text) => text
        .Replace("\r\n", "\n", StringComparison.Ordinal)
        .Replace('\r', '\n')
        .Replace('\u00A0', ' ')
        .Replace('\u2019', '\'');
}

/// <summary>
/// The Core-owned issuer and document-role selector for third-party engineer
/// reports. Selection reads the document's own printed evidence:
/// never the folder, the file name, the retained principal, or the position of
/// a value on a page.
/// </summary>
public static class ThirdPartyReportProfiles
{
    /// <summary>Versioned with the signature table; recorded on every candidate.</summary>
    public const string ProfileVersion = "third-party-report-profiles/11";

    /// <summary>The document role recorded on a selected report's candidates.</summary>
    public const string ReportDocumentRole = "third-party-engineer-report";

    /// <summary>The document role recorded on a capture PDF's rows.</summary>
    public const string VehicleCaptureDocumentRole = "vehicle-capture";

    /// <summary>
    /// The assessors the signature table names, by display name and once each,
    /// offered where an Audit's Original report names its assessor (v28 P51).
    /// </summary>
    public static IReadOnlyList<string> KnownIssuers => KnownIssuerList;

    /// <summary>The photo sheet's signature: a document that prints only photograph file names.</summary>
    internal const string ImageEvidenceSignatureKey = "image-evidence/1";

    /// <summary>Laird's own report signature.</summary>
    internal const string LairdSignatureKey = "laird/2";

    /// <summary>
    /// Exclusive's letterhead, with or without "Vehicle": the firm prints both
    /// "Exclusive Vehicle Assessors" and "Exclusive Assessors". The spacing
    /// inside the letterhead is loose either way, as it was before the short
    /// form was accepted.
    /// </summary>
    private const string ExclusiveIssuer = @"Exclusive\s*(?:Vehicle\s*)?Assessors";
    private const string ConnexusIssuer = @"Connexus\s*Vehicle\s*Assessors";
    private const string AudaglassIssuer = @"AUDAGLASS\s+ENGINEERING\s+LTD";
    private const string ErehrClaimReference = @"Your\s+Ref\s*:?\s*(?:ER)?EHR\s*\d{4,}";
    private const string RepairableReportTitle = @"REPAIRABLE\s+REPORT";

    /// <summary>
    /// The total-loss narrative title, with its dash-suffixed category
    /// annotation ("Total Loss Report - Cat S"). A PCH audit's original
    /// report prints it where a repairable report prints its own title.
    /// </summary>
    private const string TotalLossReportTitle = @"Total\s+Loss\s+Report";

    /// <summary>
    /// The narrative report titles, required as printed headings on a line of
    /// their own, with their dash-suffixed annotations ("- Amended Report",
    /// "- Cat S"): a document that only mentions a title in prose — a cover
    /// letter awaiting the report, an instruction quoting it — is not the
    /// report itself. Matched against the line-preserving document text, not
    /// the flattened form, so a heading line is told apart from a mention.
    /// </summary>
    private const string NarrativeReportTitleHeading =
        "^[ \\t]*(?:(?:Engineer\\s+Repairable\\s+Report|" + RepairableReportTitle + "|"
        + TotalLossReportTitle + ")(?:[ \\t]*-[ \\t]*[^\\n]*)?)[ \\t]*$";

    /// <summary>
    /// The heading an instruction letter prints when it commissions the work:
    /// on a line of its own, alone or with its parenthesised commissioning
    /// party ("URGENT NEW INSTRUCTION (Connexus Audit Report)",
    /// "URGENT NEW INSTRUCTION (Total Claims Solutions)"). A letter that
    /// awaits or encloses a report is not the report however the report's
    /// title is quoted, and the letter prints this heading of its own; a
    /// report whose body quotes the words in prose keeps them.
    /// </summary>
    private const string InstructionLetterHeading =
        "^[ \\t]*URGENT\\s+NEW\\s+INSTRUCTION(?:[ \\t]*\\([^)\\n]*\\))?[ \\t]*$";

    /// <summary>
    /// An actual narrative report: one of the narrative issuers' letterheads
    /// somewhere in the document, and a narrative report title printed as a
    /// heading line. The companion roles are denied this and only this, so a
    /// stand-alone companion that mentions a report, or prints its title as a
    /// line of its own without the issuer behind it, keeps its own role.
    /// </summary>
    private const string NarrativeReportAndTitleHeading =
        @"(?s)\A(?=.*(?:" + ConnexusIssuer + @"|" + ExclusiveIssuer + @"))(?=.*"
        + NarrativeReportTitleHeading + ")";

    /// <summary>
    /// The printed heading that distinguishes a Laird supplement from a full
    /// assessment report. The extraction rules gate on this same constant, so
    /// the document's own words are spelled in one place.
    /// </summary>
    internal const string SupplementaryReportTitle = @"Supplementary\s+Report";

    /// <summary>
    /// The printed heading of a capture PDF's photograph page. The signature
    /// requires it and the photograph designation finds its page by it.
    /// </summary>
    internal const string CaptureImagesHeading = @"Submitted\s+Vehicle\s+Images";

    private static readonly ThirdPartyDocumentSignature[] SignatureTable =
    [
        // Connexus prints its own signature block; note that its body text also
        // names "Exclusive Repair Network" as the commissioning party, which is
        // why the Exclusive signatures require the assessor signature line and
        // not the bare word.
        new("connexus/1", "1", "Connexus Vehicle Assessors", ThirdPartyReportFamily.Connexus,
            ThirdPartyDocumentRole.EngineerReport, ConnexusIssuer,
            [], [],
            RequiredHeadings: [NarrativeReportTitleHeading],
            NegativeHeadings: [InstructionLetterHeading]),

        // Exclusive issues both the EREHR-referenced reports and the bodyshop
        // reports; the printed claim-reference role is the only proved
        // difference, so it is required by one and denied to the other.
        new("exclusive-erehr/1", "1", "Exclusive Vehicle Assessors", ThirdPartyReportFamily.ExclusiveErehr,
            ThirdPartyDocumentRole.EngineerReport, ExclusiveIssuer,
            [ErehrClaimReference], [ConnexusIssuer],
            RequiredHeadings: [NarrativeReportTitleHeading],
            NegativeHeadings: [InstructionLetterHeading]),

        new("eva-bodyshop/1", "1", "Exclusive Vehicle Assessors", ThirdPartyReportFamily.EvaBodyshop,
            ThirdPartyDocumentRole.EngineerReport, ExclusiveIssuer,
            [], [ErehrClaimReference, ConnexusIssuer],
            RequiredHeadings: [NarrativeReportTitleHeading],
            NegativeHeadings: [InstructionLetterHeading]),

        // Laird's footer domain is its issuer evidence: the vehicle-history PDF
        // names "Laird Assessors" as a dealer without being a Laird report.
        // The full report's title names its outcome, repairable or total loss.
        new(LairdSignatureKey, "2", "Laird Assessors", ThirdPartyReportFamily.Laird,
            ThirdPartyDocumentRole.EngineerReport, @"laird-assessors\.com",
            [@"(?:(?:Repairable|Total\s+Loss)\s+Damage\s+Assessment\s+Report|" + SupplementaryReportTitle + ")"], []),

        new("montgomery/1", "1", "Montgomery Assessors", ThirdPartyReportFamily.Montgomery,
            ThirdPartyDocumentRole.EngineerReport, @"Montgomery\s*Assessors",
            [@"Consulting\s+Motor\s+Engineers"], []),

        new("sprint/1", "1", "sPrint Assessors", ThirdPartyReportFamily.SPrint,
            ThirdPartyDocumentRole.EngineerReport, @"sprintassessors@btinternet\.com",
            [@"Automotive\s+Claims\s+Assessors"], []),

        // John R Bell's reports are scans, so this text is OCR output. The form
        // prints its own reference labels, which an instruction letter that
        // merely names the firm and mentions an engineer's report does not.
        new("john-r-bell/2", "2", "John R Bell", ThirdPartyReportFamily.JohnRBell,
            ThirdPartyDocumentRole.EngineerReport, @"John\s*R\.?\s*Bell",
            [@"(?:Engineer'?s?\s+Report|Repairable\s+Report|Assessment\s+Report)", @"(?:MY\s+REF|CLAIM\s+NO)"], []),

        // Audaglass Engineering reports generated in GtEstimate Web. Plain
        // estimate exports share the GtEstimate footer and Vehicle Details
        // block without the engineer report heading, Claim Summary,
        // Repair&Vehicle Details or Audaglass issuer.
        new("audaglass/1", "1", "Audaglass Engineering Ltd", ThirdPartyReportFamily.Audaglass,
            ThirdPartyDocumentRole.EngineerReport, AudaglassIssuer,
            [
                @"Engineer\s+Report(?:\s+w/o\s+Images)?",
                @"Claim\s+Summary",
                @"Estimate\s+Details",
                @"Repair&Vehicle\s+Details",
                @"Vehicle\s+Details",
                @"GtEstimate\s+Web"
            ], []),

        // Negative roles. Each is routed to its own existing owner and emits no
        // report verdict. The flat negatives are the overlaps the corpus
        // proves: engineer reports mention Audatex and carry a "vehicle history
        // check" section, and two report families embed their own fee invoice.
        // A narrative report title denies these roles as a printed heading
        // (NegativeHeadings), so an actual report is never claimed as a
        // companion, while a stand-alone companion that merely mentions a
        // report in prose keeps its own role.
        new("audatex-estimate/1", "1", null, null,
            ThirdPartyDocumentRole.Estimate, @"Full\s+Estimate\s+Report",
            [@"Audatex"], [@"Vehicle\s*Assessors", @"laird-assessors\.com"],
            NegativeHeadings: [NarrativeReportAndTitleHeading]),

        new("motorcheck-vehicle-history/1", "1", null, null,
            ThirdPartyDocumentRole.VehicleHistory, @"Vehicle\s+History\s+Check",
            [@"Major\s+issues", @"Minor\s+issues"], [@"Vehicle\s*Assessors"],
            NegativeHeadings: [NarrativeReportAndTitleHeading]),

        new("invoice/1", "1", null, null,
            ThirdPartyDocumentRole.Invoice, @"INVOICE",
            [@"(?:Total|Amount)\s+Due"],
            [
                @"Vehicle\s*Assessors", @"laird-assessors\.com",
                @"Automotive\s+Claims\s+Assessors", @"Montgomery\s*Assessors"
            ],
            NegativeHeadings: [NarrativeReportAndTitleHeading]),

        // The Laird domain and the Supplementary heading are denied here for
        // the same reason the invoice signature denies them: a report that
        // prints an appended image filename would otherwise match this
        // signature as well as its issuer's, become Ambiguous, and yield no
        // candidate at all. The negatives are the report signals every other
        // negative signature already denies.
        new(ImageEvidenceSignatureKey, "1", null, null,
            ThirdPartyDocumentRole.ImageEvidence, @"\.(?:jpe?g|png)\b",
            [],
            [
                @"Vehicle\s*Assessors", @"Assessment\s+Report",
                @"Full\s+Estimate\s+Report", @"Vehicle\s+History\s+Check",
                @"Consulting\s+Motor\s+Engineers", @"Automotive\s+Claims\s+Assessors",
                @"laird-assessors\.com", SupplementaryReportTitle,
                AudaglassIssuer
            ],
            NegativeHeadings: [NarrativeReportAndTitleHeading]),

        // Tractable's PDF never prints its own name (its logo is an image),
        // so the layout is the evidence: the preliminary AI estimate or quote
        // heading, the vehicle block and the photograph page. Its format is
        // the same whichever Principal used the service.
        new("tractable-capture/1", "1", null, null,
            ThirdPartyDocumentRole.VehicleCapture, @"Preliminary\s+AI\s+(?:Estimate|quote)",
            [CaptureImagesHeading, @"Vehicle\s+Information", @"Registration\s+Number"], [])
    ];

    private static readonly CompiledSignature[] Compiled =
        [.. SignatureTable.Select(CompiledSignature.Compile)];

    // Recognising an Audaglass report changes no filed type (operator ruling
    // on the mileage plan, D31), so filing reads the table as it stood before
    // that family: its own signature does not count, and the photo sheet
    // signature does not deny its issuer.
    private static readonly CompiledSignature[] FilingCompiled =
    [
        .. SignatureTable
            .Where(signature => signature.Family != ThirdPartyReportFamily.Audaglass)
            .Select(signature => string.Equals(signature.Key, ImageEvidenceSignatureKey, StringComparison.Ordinal)
                ? signature with
                {
                    Negative = [.. signature.Negative.Where(negative =>
                        !string.Equals(negative, AudaglassIssuer, StringComparison.Ordinal))]
                }
                : signature)
            .Select(CompiledSignature.Compile)
    ];

    private static readonly string[] KnownIssuerList =
        SignatureTable
            .Select(signature => signature.Issuer)
            .Where(issuer => !string.IsNullOrWhiteSpace(issuer))
            .Select(issuer => issuer!)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

    /// <summary>
    /// Whether a document-owned signature establishes a non-image source role.
    /// Ambiguous signatures still establish that the source is not image-only,
    /// so every matching non-image role protects its normal intake route. This
    /// deliberately has no source context because the caller needs only the
    /// classification fact; it must not manufacture a receipt or asset identity
    /// merely to test a route guard. A capture PDF is not one: its
    /// photographs are the material image automation exists to place.
    ///
    /// A source carrying a PDF is one too, whatever its issuer: any PDF a source carries, and an uploaded PDF with a
    /// readable text layer. So is a source carrying a Word document. One signal
    /// covers the whole source, so its loose photographs are filed with it once
    /// its Case is matched. A capture PDF is known from the reading's capture
    /// designation, the one retention already made, so its signature is not
    /// matched a second time.
    /// </summary>
    internal static bool HasRecognizedNonImageDocument(
        IntakeSourceReadResult readResult,
        VehicleCaptureDesignation capture)
    {
        ArgumentNullException.ThrowIfNull(readResult);
        ArgumentNullException.ThrowIfNull(capture);

        if (CarriesDocument(readResult, capture))
        {
            return true;
        }

        var pages = ThirdPartySourcePage.Read(readResult);
        if (pages.Count == 0)
        {
            return false;
        }

        var document = Document(pages);
        var lines = LinesDocument(pages);
        return Compiled.Any(candidate =>
            candidate.Signature.Role is not (ThirdPartyDocumentRole.ImageEvidence or ThirdPartyDocumentRole.VehicleCapture)
            && candidate.Matches(document, lines));
    }

    /// <summary>
    /// Whether the source carries a file that makes it a document carrier: a
    /// PDF or a Word document. U76 was an instruction
    /// letter sent as a .docx, whose e-mail became Unidentified because only a
    /// PDF counted. Read from what the reader states it opened, with no page
    /// read and no signature match. An incomplete read asks only this. A Word
    /// document uploaded on its own is the source, not a file it carries.
    /// </summary>
    internal static bool CarriesDocument(IntakeSourceReadResult readResult, VehicleCaptureDesignation capture)
    {
        ArgumentNullException.ThrowIfNull(readResult);
        ArgumentNullException.ThrowIfNull(capture);

        return capture.Documents.Count == 0
            && (readResult.CarriesWordDocument
                || readResult.PdfReadings.Any(pdf => !pdf.IsRoot || pdf.HasTextLayer));
    }

    /// <summary>
    /// Whether one document's pages select the capture role: its signature
    /// matched and no other did, the same count <see cref="Select"/> decides by.
    /// </summary>
    internal static bool IsVehicleCapture(IReadOnlyList<ThirdPartySourcePage> pages) =>
        SoleSignature(pages) is { Role: ThirdPartyDocumentRole.VehicleCapture };

    /// <summary>
    /// Whether one document's pages select the photo sheet role: it lists its
    /// photographs by file name and no other signature claims it, the same
    /// count <see cref="Select"/> decides by and the role intake records for
    /// the file.
    /// </summary>
    internal static bool IsPhotoSheet(IReadOnlyList<ThirdPartySourcePage> pages) =>
        SoleSignature(pages) is { Role: ThirdPartyDocumentRole.ImageEvidence };

    /// <summary>
    /// Every signature one document's own text matches for filing: the table
    /// without the Audaglass family, as it stood before that family was
    /// recognised. The document's text is read flattened for the issuer and
    /// negative signals and line-preserving for the required headings, the
    /// same distinction <see cref="Select"/> makes.
    /// </summary>
    internal static IReadOnlyList<ThirdPartyDocumentSignature> FilingSignatures(string documentText) =>
        [.. FilingCompiled.Where(candidate =>
                candidate.Matches(
                    ThirdPartySourcePage.Flatten(documentText),
                    ThirdPartySourcePage.NormalizeLines(documentText)))
            .Select(candidate => candidate.Signature)];

    /// <summary>
    /// Whether one document's pages are a third-party engineer's report
    /// Pegasus recognises: exactly one signature of the whole table matches,
    /// Audaglass included, and it names a report family. That is the match
    /// <see cref="Select"/> selects, the reading intake records as Analyzed and
    /// the original report's recognition reads.
    /// </summary>
    internal static bool IsRecognisedReport(IReadOnlyList<ThirdPartySourcePage> pages) =>
        SoleSignature(pages) is { Family: not null };

    /// <summary>
    /// The one signature of the whole table one document's pages match, or
    /// null when none or more than one does.
    /// </summary>
    private static ThirdPartyDocumentSignature? SoleSignature(IReadOnlyList<ThirdPartySourcePage> pages)
    {
        if (pages.Count == 0)
        {
            return null;
        }

        var document = Document(pages);
        var lines = LinesDocument(pages);
        var matched = Compiled.Where(candidate => candidate.Matches(document, lines)).Take(2).ToArray();
        return matched.Length == 1 ? matched[0].Signature : null;
    }

    private static string Document(IReadOnlyList<ThirdPartySourcePage> pages) =>
        string.Join(' ', pages.Select(page => page.Flat));

    /// <summary>
    /// One document's text with its line breaks kept, so a required heading is
    /// matched as the line it prints on.
    /// </summary>
    private static string LinesDocument(IReadOnlyList<ThirdPartySourcePage> pages) =>
        string.Join("\n", pages.Select(page => page.Text));

    /// <summary>
    /// Selects the issuer family or the explicit non-report role for one source.
    /// Every signature is evaluated; the outcome is decided by how many matched.
    /// </summary>
    internal static ThirdPartyReportSelection Select(
        IReadOnlyList<ThirdPartySourcePage> pages,
        ThirdPartyReportSourceContext context)
    {
        if (pages.Count == 0)
        {
            return Verdict(
                ThirdPartySelectionOutcome.NotApplicable,
                ThirdPartySelectionReason.TextUnavailableRequiresOcr,
                null,
                null,
                context,
                [],
                SourceCandidateDisposition.Missing,
                null);
        }

        var document = Document(pages);
        var lines = LinesDocument(pages);
        var matches = new List<ThirdPartyDocumentSignatureMatch>();
        CompiledSignature? single = null;
        foreach (var candidate in Compiled)
        {
            if (!candidate.Matches(document, lines))
            {
                continue;
            }

            single = candidate;
            matches.Add(candidate.Describe(pages));
        }

        if (matches.Count == 0)
        {
            return Verdict(
                ThirdPartySelectionOutcome.NotApplicable,
                ThirdPartySelectionReason.NoDocumentSignature,
                null,
                null,
                context,
                matches,
                SourceCandidateDisposition.Missing,
                null);
        }

        if (matches.Count > 1)
        {
            return Verdict(
                ThirdPartySelectionOutcome.Ambiguous,
                ThirdPartySelectionReason.MultipleDocumentSignatures,
                null,
                null,
                context,
                matches,
                SourceCandidateDisposition.Ambiguous,
                matches[0]);
        }

        var matched = matches[0];
        var signature = single!.Signature;
        return signature.Family is { } family
            ? Verdict(
                ThirdPartySelectionOutcome.Selected,
                ThirdPartySelectionReason.DocumentSignatureMatched,
                family,
                signature.Role,
                context,
                matches,
                SourceCandidateDisposition.Usable,
                matched)
            : Verdict(
                ThirdPartySelectionOutcome.NotApplicable,
                ThirdPartySelectionReason.NonReportDocumentRole,
                null,
                signature.Role,
                context,
                matches,
                SourceCandidateDisposition.Missing,
                matched);
    }

    /// <summary>The document-role string recorded on persisted source rows.</summary>
    public static string DocumentRoleCode(ThirdPartyDocumentRole? role) => role switch
    {
        ThirdPartyDocumentRole.EngineerReport => ReportDocumentRole,
        ThirdPartyDocumentRole.Estimate => "estimate",
        ThirdPartyDocumentRole.VehicleHistory => "vehicle-history",
        ThirdPartyDocumentRole.Invoice => "invoice",
        ThirdPartyDocumentRole.ImageEvidence => "image-evidence",
        ThirdPartyDocumentRole.VehicleCapture => VehicleCaptureDocumentRole,
        _ => "unclassified"
    };

    /// <summary>
    /// Builds the selection and the issuer row that records it.
    ///
    /// The row's locator is the matched signature's own page and label. Where no
    /// signature matched there is no page to name — a scan-only source matches
    /// none precisely because its text could not be read — so the row falls back
    /// to the document-level locator the caller supplied
    /// (<see cref="ThirdPartyReportSourceContext.SourceLabel"/>). Until that
    /// fallback existed the row was persisted naming no source at all, and the
    /// C05-R-11 recording gate is what made it reach storage (C05-R-16).
    /// </summary>
    private static ThirdPartyReportSelection Verdict(
        ThirdPartySelectionOutcome outcome,
        ThirdPartySelectionReason reason,
        ThirdPartyReportFamily? family,
        ThirdPartyDocumentRole? role,
        ThirdPartyReportSourceContext context,
        IReadOnlyList<ThirdPartyDocumentSignatureMatch> matches,
        SourceCandidateDisposition disposition,
        ThirdPartyDocumentSignatureMatch? evidence) =>
        new(
            outcome,
            reason,
            family,
            role,
            ThirdPartySourceCandidates.Create(
                context,
                ThirdPartyReportFields.Issuer,
                DocumentRoleCode(role),
                rawValue: evidence?.Evidence,
                normalizedValue: evidence?.Issuer,
                page: evidence?.Page,
                sourceLabel: evidence?.SourceLabel is { Length: > 0 } label
                    ? label
                    : context.SourceLabel,
                policyVersion: ProfileVersion,
                disposition: disposition),
            matches);

    private sealed record CompiledSignature(
        ThirdPartyDocumentSignature Signature,
        Regex Issuer,
        IReadOnlyList<Regex> Required,
        IReadOnlyList<Regex> Negative,
        IReadOnlyList<Regex> RequiredHeadings,
        IReadOnlyList<Regex> NegativeHeadings)
    {
        public static CompiledSignature Compile(ThirdPartyDocumentSignature signature) =>
            new(
                signature,
                ThirdPartyRegex.Create(signature.IssuerPattern),
                [.. signature.Required.Select(ThirdPartyRegex.Create)],
                [.. signature.Negative.Select(ThirdPartyRegex.Create)],
                [.. (signature.RequiredHeadings ?? []).Select(ThirdPartyRegex.CreateMultiline)],
                [.. (signature.NegativeHeadings ?? []).Select(ThirdPartyRegex.CreateMultiline)]);

        /// <summary>
        /// The signature's signals on one document: the issuer, every required
        /// signal, every required heading line on the line-preserving text and
        /// none of the negatives or negative heading lines. The heading
        /// signals are what tell a printed title or a printed instruction
        /// heading from a document that merely mentions one.
        /// </summary>
        public bool Matches(string flatDocument, string lineDocument) =>
            Issuer.IsMatch(flatDocument)
            && Required.All(required => required.IsMatch(flatDocument))
            && RequiredHeadings.All(heading => heading.IsMatch(lineDocument))
            && !Negative.Any(negative => negative.IsMatch(flatDocument))
            && !NegativeHeadings.Any(heading => heading.IsMatch(lineDocument));

        public ThirdPartyDocumentSignatureMatch Describe(IReadOnlyList<ThirdPartySourcePage> pages)
        {
            foreach (var page in pages)
            {
                var match = Issuer.Match(page.Flat);
                if (match.Success)
                {
                    return new(
                        Signature.Key,
                        Signature.Issuer,
                        Signature.Family,
                        Signature.Role,
                        page.Page,
                        page.SourceLabel,
                        match.Value.Trim());
                }
            }

            // The signal spans a page boundary in the flattened document; the
            // signature still matched, so record it without a page locator.
            return new(
                Signature.Key,
                Signature.Issuer,
                Signature.Family,
                Signature.Role,
                null,
                pages.Count > 0 ? pages[0].SourceLabel : string.Empty,
                Signature.IssuerPattern);
        }
    }
}

/// <summary>
/// Every regular expression this profile family uses carries the repository's
/// 100 ms match timeout and is culture-invariant.
/// </summary>
internal static class ThirdPartyRegex
{
    public static Regex Create(string pattern) =>
        new(
            pattern,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(100));

    public static Regex CreateMultiline(string pattern) =>
        new(
            pattern,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline,
            TimeSpan.FromMilliseconds(100));
}

/// <summary>
/// Builds the shared <see cref="SourceFieldCandidate"/> rows. Identifiers are
/// derived from the immutable source hash, occurrence, field role and locator,
/// so replaying the same bytes reproduces the same rows exactly.
/// </summary>
internal static class ThirdPartySourceCandidates
{
    public static SourceFieldCandidate Create(
        ThirdPartyReportSourceContext context,
        string field,
        string documentRole,
        string? rawValue,
        string? normalizedValue,
        int? page,
        string sourceLabel,
        string policyVersion,
        SourceCandidateDisposition disposition,
        string partyRole = "",
        string referenceRole = "",
        string? unit = null,
        string? currency = null,
        string? cell = null,
        string? region = null,
        int ordinal = 0) =>
        new(
            DeterministicId(context, field, partyRole, referenceRole, page, rawValue, disposition, ordinal),
            context.ReceiptId,
            context.DocumentId,
            context.DocumentVersionId,
            context.IntakeAssetId,
            context.Sha256,
            context.Occurrence,
            documentRole,
            partyRole,
            referenceRole,
            field,
            rawValue,
            normalizedValue,
            unit,
            currency,
            sourceLabel,
            page,
            cell,
            null,
            region,
            context.ReaderVersion,
            policyVersion,
            disposition);

    private static Guid DeterministicId(
        ThirdPartyReportSourceContext context,
        string field,
        string partyRole,
        string referenceRole,
        int? page,
        string? rawValue,
        SourceCandidateDisposition disposition,
        int ordinal)
    {
        var key = string.Join(
            '\u001F',
            context.Sha256,
            context.Occurrence.ToString(CultureInfo.InvariantCulture),
            field,
            partyRole,
            referenceRole,
            page?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            rawValue ?? string.Empty,
            disposition.ToString(),
            // Zero for every printed value: one row per (field, role, page,
            // value), so the printed values need nothing to tell them apart.
            // A finding passes its position in the raised order, because two
            // findings can legitimately state the same sentence about the same
            // page (C05-R-12). That position is part of the key, so adding a
            // finding rule ahead of an existing one changes the derived id of
            // every finding after it — the same version boundary a changed raw
            // value already crosses, and safe for the same reason: nothing
            // reads a candidate id across runs (C05-R-20).
            ordinal.ToString(CultureInfo.InvariantCulture));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        Span<byte> bytes = stackalloc byte[16];
        hash.AsSpan(0, 16).CopyTo(bytes);
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes);
    }
}
